using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Execution;
using System.Collections.Immutable;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Execution;
using Cohesive.Storage;

namespace Cohesive.Api.Execution.Services;

/// <summary>Routes endpoint selections by canonical entity placement before any native preparation.</summary>
public sealed class ServiceStorageComposition : IServiceStorageComposition
{
    readonly ImmutableArray<(string Name, IServiceStorageComposition Storage)> sources;
    readonly Dictionary<ValueContract, int> repositories = [];
    readonly Dictionary<RelationQueryPlanComponentFingerprint, int> queries = [];
    ImmutableArray<IServiceStorageComposition> prepared;
    ServiceStorageExplanation? explanation;
    /// <summary>Offline admission evidence, available only after successful validation. This is not native readiness.</summary>
    /// <exception cref="InvalidOperationException">Admission has not succeeded.</exception>
    public ServiceStorageExplanation Explanation => explanation ?? throw new InvalidOperationException("Validate endpoint selections before explaining storage.");

    /// <summary>Creates an offline ownership scope; repeated composition instances are shared.</summary>
    /// <param name="compositions">Storage declarations, independent of API selections.</param>
    public ServiceStorageComposition(IEnumerable<IServiceStorageComposition> compositions)
        : this(compositions.Select(source => (source.GetType().FullName!, source))) { }

    /// <summary>Creates a named scope for attributable ownership diagnostics.</summary>
    /// <param name="compositions">Contributing model names and their storage declarations, in explicit preparation order.</param>
    public ServiceStorageComposition(IEnumerable<(string Name, IServiceStorageComposition Storage)> compositions)
    {
        ArgumentNullException.ThrowIfNull(compositions);
        sources = [.. compositions.DistinctBy(item => item.Storage, ReferenceEqualityComparer.Instance)];
        Observations = [.. sources.SelectMany(source => source.Storage.Observations).Distinct()];
        Shapes = [.. sources.SelectMany(source => source.Storage.Shapes).Distinct()];
        Bindings = [.. sources.SelectMany(source => source.Storage.Bindings).Distinct(ReferenceEqualityComparer.Instance)];
    }
    /// <inheritdoc />
    public ImmutableArray<ValueContract> Observations { get; }
    /// <inheritdoc />
    public ImmutableArray<QualifiedShapeId> Shapes { get; }
    /// <inheritdoc />
    public ImmutableArray<object> Bindings { get; }
    /// <inheritdoc />
    public IServiceStorageComposition PrepareQueries(ImmutableArray<ServiceQuerySelection> selections)
    {
        var selected = new ServiceStorageComposition(sources);
        selected.Admit([], selections);
        return selected;
    }
    /// <summary>Aggregates ownership failures, then prepares all selected queries offline. No native clients are accessed.</summary>
    /// <param name="plans">Complete endpoint plans from independent API modules.</param>
    public void Validate(IEnumerable<ServiceImplementationPlan> plans)
    {
        ArgumentNullException.ThrowIfNull(plans);
        var selected = plans.ToArray();
        Admit(selected.SelectMany(plan => plan.RepositoryRequirements),
            selected.SelectMany(plan => plan.QueryDependencies.Queries).ToImmutableArray(),
            selected.SelectMany(plan => plan.Implementations).Where(item => !item.AtomicRepositories.IsDefault));
    }
    void Admit(IEnumerable<ValueContract> required, ImmutableArray<ServiceQuerySelection> selections,
        IEnumerable<ServiceEndpointImplementation>? atomic = null)
    {
        if (!prepared.IsDefault) throw new InvalidOperationException("Storage admission is already complete.");
        List<DocumentValidationDiagnostic> diagnostics = [];
        var repositoryOwners = new Dictionary<ValueContract, List<int>>();
        var bindingOwners = new Dictionary<object, List<int>>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < sources.Length; index++)
        {
            foreach (var contract in sources[index].Storage.Observations.Distinct())
            {
                if (!repositoryOwners.TryGetValue(contract, out var owners)) repositoryOwners.Add(contract, owners = []);
                owners.Add(index);
            }
            foreach (var binding in sources[index].Storage.Bindings.Distinct(ReferenceEqualityComparer.Instance))
            {
                if (!bindingOwners.TryGetValue(binding, out var owners)) bindingOwners.Add(binding, owners = []);
                owners.Add(index);
            }
        }
        string Names(IEnumerable<int> owners) => string.Join(", ", owners.Select(index => sources[index].Name));
        void Error(string code, string message) => diagnostics.Add(new("services.storage." + code, DiagnosticSeverity.Error, message, "/services/storage"));
        foreach (var (contract, owners) in repositoryOwners.Where(pair => pair.Value.Count > 1))
            Error("ambiguousRepository", $"Observation '{contract}' is supplied by competing models: {Names(owners)}.");
        foreach (var (binding, owners) in bindingOwners.Where(pair => pair.Value.Count > 1))
            Error("ambiguousResource", $"Native binding '{binding.GetType().FullName}' is reused by competing models: {Names(owners)}. Share one composition.");
        foreach (var contract in required.Distinct().Where(contract => !repositoryOwners.ContainsKey(contract)))
            Error("repositoryMissing", $"No storage model supplies observation '{contract}'. Candidates: {Names(Enumerable.Range(0, sources.Length))}.");

        var placements = repositoryOwners.Where(pair => pair.Value.Count == 1)
            .ToDictionary(pair => pair.Key, pair => pair.Value[0]);
        foreach (var item in atomic ?? [])
        {
            // Missing and ambiguous repositories already have precise diagnostics above.
            if (!item.AtomicRepositories.All(placements.ContainsKey)) continue;
            try { SelectAtomicOwner(item.Service?.Operation.Id ?? item.Endpoint.Id.Value, item.AtomicRepositories, placements); }
            catch (ServiceBindingValidationException error) { diagnostics.AddRange(error.Validation.Diagnostics); }
        }

        // Resource identity, not binding object identity, owns the history policy.
        var histories = sources.SelectMany((source, index) => source.Storage.Bindings
            .OfType<IStorageHistoryBinding>()
            .Select(binding => (Declaration: binding.HistoryDeclaration, Owner: index)))
            .Where(item => item.Declaration is not null)
            .GroupBy(item => item.Declaration!.Resource, StringComparer.Ordinal);
        foreach (var history in histories)
            if (history.Select(item => item.Declaration).Distinct().Skip(1).Any())
                Error("historyConflict", $"Resource '{history.Key}' has conflicting history policies in models: {Names(history.Select(item => item.Owner).Distinct())}.");

        var explainedQueries = new List<ServiceQueryPlacement>();
        var routed = sources.Select(_ => new List<ServiceQuerySelection>()).ToArray();
        var queryOwners = new Dictionary<RelationQueryPlanComponentFingerprint, int>();
        var identities = new Dictionary<RelationQueryPlanComponentFingerprint, ServiceQuerySelection>();
        var revisions = new Dictionary<(string Id, string Revision), RelationQueryPlanComponentFingerprint>();
        foreach (var selection in selections)
        {
            var compilation = RelationQueryStaticCompiler.Compile(selection.Request);
            if (!compilation.IsSuccessful)
            {
                diagnostics.AddRange(compilation.Diagnostics);
                continue;
            }
            var key = ServiceQueryIdentity.For(compilation, out var planReference);
            var revision = (selection.Reference.DefinitionId.Value, selection.Reference.RevisionId.Value);
            if (revisions.TryGetValue(revision, out var priorKey) && priorKey != key)
            {
                Error("querySelectionMismatch", $"Query '{revision.Item1}@{revision.Item2}' names different canonical compilation inputs across modules.");
                continue;
            }
            revisions[revision] = key;
            if (identities.TryGetValue(key, out var previous))
            {
                if (previous.Reference != selection.Reference || previous.MaximumRows != selection.MaximumRows
                    || previous.MaximumBytes != selection.MaximumBytes || previous.Consistency != selection.Consistency)
                    Error("querySelectionMismatch", $"Query '{selection.Reference.DefinitionId}' has conflicting revisions, bounds or consistency across modules.");
                continue;
            }
            identities.Add(key, selection);
            var inputs = compilation.Plan!.InputContract;
            var shapes = inputs.Sources.Select(source => source.Shape).Concat(inputs.Traversals.Select(source => source.ResultShape)).Distinct().ToArray();
            var owners = Enumerable.Range(0, sources.Length).Where(index => shapes.Length > 0 && shapes.All(sources[index].Storage.Shapes.Contains)).ToArray();
            if (owners.Length != 1)
            {
                Error(owners.Length == 0 ? "queryMissing" : "ambiguousQuery",
                    $"Query '{selection.Reference.DefinitionId}' sources [{string.Join(", ", shapes.AsEnumerable())}] require one complete placement; " +
                    $"models: {Names(owners.Length == 0 ? Enumerable.Range(0, sources.Length) : owners)}. Cross-store reads require an explicit composed storage declaration.");
                continue;
            }
            queryOwners.Add(key, owners[0]); routed[owners[0]].Add(selection);
            explainedQueries.Add(new(selection.Reference, planReference,
                [.. shapes.OrderBy(shape => shape.ToString(), StringComparer.Ordinal)], sources[owners[0]].Name,
                selection.Consistency, selection.MaximumRows, selection.MaximumBytes));
        }
        if (diagnostics.Count > 0) throw new ServiceBindingValidationException(new([.. diagnostics]));
        // Provider planning, including consistency validation, is still offline and must succeed everywhere before IO.
        var admitted = ImmutableArray.CreateBuilder<IServiceStorageComposition>(sources.Length);
        for (var index = 0; index < sources.Length; index++)
        {
            try { admitted.Add(sources[index].Storage.PrepareQueries([.. routed[index]])); }
            catch (ServiceBindingValidationException error)
            {
                diagnostics.AddRange(error.Validation.Diagnostics);
            }
        }
        if (diagnostics.Count > 0) throw new ServiceBindingValidationException(new([.. diagnostics]));
        var preparations = admitted.ToImmutable();
        for (var index = 0; index < explainedQueries.Count; index++)
        {
            var placement = explainedQueries[index];
            var key = RelationQueryCompiledPlanReferenceFingerprinter.Compute(placement.Plan);
            explainedQueries[index] = placement with { Read = preparations[queryOwners[key]].DescribeRead(identities[key])
                ?? throw Failure("services.storage.readDescriptionMissing", "The admitted query must declare its serving backend and consistency.") };
        }
        var completedExplanation = new ServiceStorageExplanation(
            [.. explainedQueries.OrderBy(query => query.Query.DefinitionId.Value, StringComparer.Ordinal)],
            [.. repositoryOwners.OrderBy(pair => pair.Key.ToString(), StringComparer.Ordinal)
                .Select(pair => new ServiceRepositoryPlacement(pair.Key, sources[pair.Value[0]].Name))]);
        foreach (var entry in placements) repositories.Add(entry.Key, entry.Value);
        foreach (var entry in queryOwners) queries.Add(entry.Key, entry.Value);
        prepared = preparations;
        explanation = completedExplanation;
    }
    /// <inheritdoc />
    public ServiceQueryReadSelection DescribeRead(ServiceQuerySelection query)
    {
        var key = ServiceQueryIdentity.For(query.Request);
        if (prepared.IsDefault || !queries.TryGetValue(key, out var owner))
            throw Failure("services.storage.queryMissing", "Admit the query before describing its read binding.");
        return prepared[owner].DescribeRead(query);
    }
    /// <inheritdoc />
    public async ValueTask<IServicePersistence> BindAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        if (prepared.IsDefault) throw new InvalidOperationException("Validate endpoint selections before native preparation.");
        var runtimes = new IServicePersistence[prepared.Length];
        for (var index = 0; index < prepared.Length; index++)
            runtimes[index] = await prepared[index].BindAsync(services, cancellationToken).ConfigureAwait(false);
        return new Persistence(this, runtimes);
    }
    static ServiceBindingValidationException Failure(string code, string message) =>
        new(new([new(code, DiagnosticSeverity.Error, message, "/services/storage")]));

    int SelectAtomicOwner(string operation, ImmutableArray<ValueContract> required,
        IReadOnlyDictionary<ValueContract, int> placements)
    {
        if (required.IsEmpty)
            throw Failure("services.storage.atomicPlacement",
                $"Command '{operation}' has no repository from which to select its transaction owner.");
        var owners = required.Select(contract => placements.TryGetValue(contract, out var index) ? index
            : throw Failure("services.storage.repositoryMissing", $"No admitted storage supplies observation '{contract}'."))
            .Distinct().ToArray();
        if (owners.Length != 1)
            throw Failure("services.storage.atomicPlacement",
                $"Command '{operation}' spans stores: {string.Join(", ", owners.Select(index => sources[index].Name))}. One transaction requires one owner.");
        return owners[0];
    }

    sealed class Persistence(ServiceStorageComposition owner, IServicePersistence[] sources) : IAtomicServicePersistence
    {
        public bool SupportsCurrentMembership => true;

        public IAtomicProcessBinding BindAtomic<TInput, TResult>(ProcessModel<TInput, TResult> model,
            InteractionAuthorityScope scope, ServiceProcessOperation operation, IServiceInvocationAuthorization authorization,
            ParticipantGrant? participant = null)
        {
            // Direct callers can supply a different model after offline admission. Verify the entire
            // dependency set before allowing one native provider to own its transaction.
            var required = new ServiceDependencies().Process(model).RepositoryRequirements(model.Definition.Definition);
            var target = owner.SelectAtomicOwner(operation.Id, required, owner.repositories);
            if (sources[target] is not IAtomicServicePersistence atomic)
                throw Failure("services.binding.atomicityUnsupported", $"Command '{operation.Id}' requires one transactional provider.");
            if (authorization is IdentityServiceInvocationAuthorization { Directory: not null } && !atomic.SupportsCurrentMembership)
                throw Failure("services.binding.membershipUnsupported", $"Command '{operation.Id}' cannot enlist its membership authority.");
            return atomic.BindAtomic(model, scope, operation, authorization, participant);
        }

        public IEntityRepository Repository(ValueContract observation) => owner.repositories.TryGetValue(observation, out var index)
            ? sources[index].Repository(observation)
            : throw Failure("services.storage.repositoryMissing", $"No admitted storage supplies observation '{observation}'.");
        public IRelationQueryReader<TInput, TResult> Query<TInput, TResult>(RelationQuery<TInput, TResult> query,
            int maximumRows, long maximumBytes, RelationQueryConsistency consistency) =>
            owner.queries.TryGetValue(ServiceQueryIdentity.For(query.CompilationRequest), out var index)
                ? sources[index].Query(query, maximumRows, maximumBytes, consistency)
                : throw Failure("services.storage.queryMissing", "The query has no admitted storage placement.");
    }
}
