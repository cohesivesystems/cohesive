using System.Collections.Immutable;
using Cohesive.Control;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;

namespace Cohesive.Storage.Materialization;

/// <summary>Entry point for deterministic C# authoring of canonical materialization definitions.</summary>
public static class Materialization
{
    /// <summary>Declares a retained change feed for each input of a rooted projection.</summary>
    /// <typeparam name="TResult">Nested result type of the projection.</typeparam>
    /// <param name="id">Stable logical view identity.</param>
    /// <param name="relation">Exact relation used for hydration and dependency tracking.</param>
    /// <returns>A builder for the baseline and incremental feed plan.</returns>
    /// <exception cref="ArgumentException">The identity is undefined or the relation is null.</exception>
    /// <exception cref="NotSupportedException">The relation requires more than one root or non-page acquisition.</exception>
    public static RootedSynchronizationBuilder<TResult> Synchronize<TResult>(
        MaterializationId id, RootedRelation<TResult> relation) where TResult : class => new(id, relation);

    /// <summary>Publishes the complete value of a typed query separately for each invocation key.</summary>
    public static PerInputMaterialization<TInput, TResult> DefinePerInput<TInput, TResult>(
        MaterializationId id, RelationQuery<TInput, TResult> query) where TInput : notnull => new(id, query);

    /// <summary>Materializes the complete output of an admitted typed rooted relation.</summary>
    /// <typeparam name="TResult">Nested result observation type.</typeparam>
    /// <param name="id">Stable materialization identity.</param>
    /// <param name="relation">Shared relation used by live reads and hydration.</param>
    /// <returns>A builder retaining that exact relation and its complete output.</returns>
    /// <exception cref="ArgumentNullException">The relation is null.</exception>
    /// <exception cref="ArgumentException">Compilation fails.</exception>
    public static MaterializationDefinitionBuilder Define<TResult>(MaterializationId id, RootedRelation<TResult> relation)
        where TResult : class
    {
        ArgumentNullException.ThrowIfNull(relation);
        var compiled = RelationQueryStaticCompiler.Compile(relation.Definition);
        if (!compiled.IsSuccessful)
            throw new ArgumentException(string.Join("; ", compiled.Diagnostics), nameof(relation));
        var output = compiled.Plan!.RequirementGraph.Outputs.Single(value => value.Field is null);
        return new(id, relation.Definition, output.Id);
    }

    /// <summary>Begins authoring one relation-derived materialization definition.</summary>
    /// <param name="id">Stable logical materialization identity.</param>
    /// <param name="relation">Exact Relations compilation request retained by the canonical definition.</param>
    /// <param name="output">Canonical complete relation output selected for materialization.</param>
    /// <returns>A fresh builder that lowers exclusively to canonical <see cref="MaterializationDefinition"/> IR.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="relation"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="id"/> or <paramref name="output"/> is default, Relations compilation fails, or the output is
    /// absent from the compiled plan.
    /// </exception>
    /// <exception cref="InvalidOperationException">A Relations semantic snapshot has no canonical representation.</exception>
    /// <exception cref="NotSupportedException">A Relations semantic snapshot contains an unsupported value.</exception>
    public static MaterializationDefinitionBuilder Define(
        MaterializationId id,
        RelationQueryCompilationRequest relation,
        RelationQueryOutputId output) =>
        new(id, relation, output);
}

/// <summary>
/// Mutable C# authoring projection that deterministically lowers declared policies and profiles into canonical
/// materialization IR.
/// </summary>
/// <remarks>
/// The builder and its convenience profiles are not semantic authorities. <see cref="Build"/> produces an immutable
/// <see cref="MaterializationDefinition"/> and authoritative <see cref="MaterializationDefinitionValidator"/>
/// diagnostics. No callback, provider type, endpoint, or ambient configuration is retained.
/// </remarks>
public sealed class MaterializationDefinitionBuilder
{
    readonly MaterializationId id;
    readonly MaterializationRelationReference relation;
    readonly CompiledRelationQueryPlan plan;
    MaterializationUpdatePolicy? updatePolicy;
    MaterializationFailurePolicy? failurePolicy;
    MaterializationFreshnessPolicy? freshnessPolicy;
    ExecutionProvenance? provenance;
    ImmutableArray<MaterializationSourceRequirement>? explicitSources;
    AuthoringBounds? relationRebuildBounds;
    BaselineCatchUpAuthoringBounds? relationBaselineCatchUpBounds;
    ImmutableArray<MaterializationCapabilityRequirement>? explicitTargetCapabilities;
    AuthoringBounds? generationalIndexBounds;
    ImmutableArray<ControlLoopDefinition> controlLoops = [];
    ImmutableArray<MaterializationIndexSyncControlWorkloadBinding> controlWorkloads = [];
    bool controlsConfigured;

    internal MaterializationDefinitionBuilder(
        MaterializationId id,
        RelationQueryCompilationRequest relation,
        RelationQueryOutputId output)
    {
        if (string.IsNullOrWhiteSpace(id.Value))
        {
            throw new ArgumentException("A materialization authoring session requires a stable identity.", nameof(id));
        }

        ArgumentNullException.ThrowIfNull(relation);
        this.id = id;
        this.relation = MaterializationRelationReference.From(relation, output, out plan);
    }

    /// <summary>Declares the synchronization modes, convergence protocol, and target idempotency contract.</summary>
    /// <param name="policy">Canonical update policy to retain.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">An update policy was already declared.</exception>
    public MaterializationDefinitionBuilder WithUpdatePolicy(MaterializationUpdatePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        EnsureUnset(updatePolicy, "The materialization update policy is already configured.");
        updatePolicy = policy;
        return this;
    }

    /// <summary>
    /// Derives every bounded rebuild read and continuation requirement from the exact compiled Relations acquisition
    /// contract.
    /// </summary>
    /// <param name="maximumItems">Largest requested item count for one source read.</param>
    /// <param name="maximumBytes">Largest requested encoded-byte count for one source read.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A supplied bound is not positive or portable.</exception>
    /// <exception cref="InvalidOperationException">Source requirements were already configured.</exception>
    public MaterializationDefinitionBuilder WithBoundedRelationRebuildSources(
        long maximumItems,
        long maximumBytes)
    {
        EnsureSourcesUnset();
        relationRebuildBounds = AuthoringBounds.Create(maximumItems, maximumBytes);
        return this;
    }

    /// <summary>
    /// Derives bounded relation reads, continuations, and complete before-image change delivery for a rebuild that
    /// converges into incremental maintenance.
    /// </summary>
    /// <param name="maximumReadItems">Largest requested item count for one source or inverse-impact read.</param>
    /// <param name="maximumReadBytes">Largest requested encoded-byte count for one source or inverse-impact read.</param>
    /// <param name="maximumChangeItems">Largest requested delivery count for one source change page.</param>
    /// <param name="maximumChangeBytes">Largest requested encoded-byte count for one source change page.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A supplied bound is not positive or portable.</exception>
    /// <exception cref="InvalidOperationException">Source requirements were already configured.</exception>
    public MaterializationDefinitionBuilder WithBoundedRelationBaselineCatchUpSources(
        long maximumReadItems,
        long maximumReadBytes,
        long maximumChangeItems,
        long maximumChangeBytes)
    {
        EnsureSourcesUnset();
        relationBaselineCatchUpBounds = new(
            Read: AuthoringBounds.Create(maximumReadItems, maximumReadBytes),
            Change: AuthoringBounds.Create(maximumChangeItems, maximumChangeBytes));
        return this;
    }

    /// <summary>Declares complete custom source requirements when a convenience profile is insufficient.</summary>
    /// <param name="sources">One requirement set for every exact Relations acquisition input.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">Source requirements were already configured.</exception>
    public MaterializationDefinitionBuilder WithSources(
        ImmutableArray<MaterializationSourceRequirement> sources)
    {
        EnsureSourcesUnset();
        explicitSources = sources.IsDefault ? [] : sources;
        return this;
    }

    /// <summary>
    /// Declares the canonical capability closure for an isolated, validated, atomically promoted index generation.
    /// </summary>
    /// <param name="maximumItems">Largest requested item count for one target bulk.</param>
    /// <param name="maximumBytes">Largest requested encoded-byte count for one target bulk.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A supplied bound is not positive or portable.</exception>
    /// <exception cref="InvalidOperationException">Target requirements were already configured.</exception>
    public MaterializationDefinitionBuilder WithGenerationalIndexTarget(
        long maximumItems,
        long maximumBytes)
    {
        EnsureTargetUnset();
        generationalIndexBounds = AuthoringBounds.Create(maximumItems, maximumBytes);
        return this;
    }

    /// <summary>Declares complete custom target requirements when a convenience profile is insufficient.</summary>
    /// <param name="capabilities">Backend-independent target capability requirements.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">Target requirements were already configured.</exception>
    public MaterializationDefinitionBuilder WithTargetCapabilities(
        ImmutableArray<MaterializationCapabilityRequirement> capabilities)
    {
        EnsureTargetUnset();
        explicitTargetCapabilities = capabilities.IsDefault ? [] : capabilities;
        return this;
    }

    /// <summary>Declares bounded operation retry and exhausted-attempt behavior.</summary>
    /// <param name="policy">Canonical failure policy to retain.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">A failure policy was already declared.</exception>
    public MaterializationDefinitionBuilder WithFailurePolicy(MaterializationFailurePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        EnsureUnset(failurePolicy, "The materialization failure policy is already configured.");
        failurePolicy = policy;
        return this;
    }

    /// <summary>Declares end-to-end visible freshness requirements.</summary>
    /// <param name="policy">Canonical freshness policy to retain.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">A freshness policy was already declared.</exception>
    public MaterializationDefinitionBuilder WithFreshnessPolicy(MaterializationFreshnessPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        EnsureUnset(freshnessPolicy, "The materialization freshness policy is already configured.");
        freshnessPolicy = policy;
        return this;
    }

    /// <summary>Declares portable Control loops and their explicit rebuild or realtime workload bindings.</summary>
    /// <param name="loops">Portable Control definitions.</param>
    /// <param name="workloads">Exactly one workload binding for every supplied loop.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">Control loops were already declared.</exception>
    public MaterializationDefinitionBuilder WithControls(
        ImmutableArray<ControlLoopDefinition> loops,
        ImmutableArray<MaterializationIndexSyncControlWorkloadBinding> workloads = default)
    {
        if (controlsConfigured)
        {
            throw new InvalidOperationException("Materialization Control loops are already configured.");
        }

        controlLoops = loops.IsDefault ? [] : loops;
        controlWorkloads = workloads.IsDefault ? [] : workloads;
        controlsConfigured = true;
        return this;
    }

    /// <summary>Declares required producer and source attribution for the canonical definition.</summary>
    /// <param name="value">Canonical execution provenance to retain.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Provenance was already declared.</exception>
    public MaterializationDefinitionBuilder WithProvenance(ExecutionProvenance value)
    {
        ArgumentNullException.ThrowIfNull(value);
        EnsureUnset(provenance, "Materialization provenance is already configured.");
        provenance = value;
        return this;
    }

    /// <summary>Lowers the complete authoring state into canonical immutable IR and authoritative validation.</summary>
    /// <returns>The canonical definition and its deterministic semantic validation.</returns>
    /// <exception cref="InvalidOperationException">
    /// An update, source, target, failure, freshness, or provenance declaration is absent.
    /// </exception>
    /// <exception cref="ArgumentException">A lowered canonical constructor invariant is invalid.</exception>
    /// <exception cref="NotSupportedException">Canonical validation encounters an unsupported semantic value.</exception>
    public MaterializationDefinitionAuthoringResult Build()
    {
        var declaredUpdatePolicy = updatePolicy
            ?? throw Missing("an update policy", nameof(WithUpdatePolicy));
        var sources = explicitSources
            ?? (relationRebuildBounds is { } sourceBounds
                ? CreateRelationRebuildSources(declaredUpdatePolicy, sourceBounds)
                : relationBaselineCatchUpBounds is { } baselineCatchUpBounds
                    ? CreateRelationBaselineCatchUpSources(declaredUpdatePolicy, baselineCatchUpBounds)
                    : throw Missing("source requirements", nameof(WithBoundedRelationRebuildSources)));
        var targetCapabilities = explicitTargetCapabilities
            ?? (generationalIndexBounds is { } targetBounds
                ? CreateGenerationalIndexTarget(declaredUpdatePolicy, targetBounds)
                : throw Missing("target requirements", nameof(WithGenerationalIndexTarget)));
        var declaredFailurePolicy = failurePolicy
            ?? throw Missing("a failure policy", nameof(WithFailurePolicy));
        var declaredFreshnessPolicy = freshnessPolicy
            ?? throw Missing("a freshness policy", nameof(WithFreshnessPolicy));
        var declaredProvenance = provenance
            ?? throw Missing("provenance", nameof(WithProvenance));

        MaterializationDefinition definition = new(
            id,
            relation,
            sources,
            targetCapabilities,
            declaredUpdatePolicy,
            declaredFailurePolicy,
            declaredFreshnessPolicy,
            controlLoops,
            declaredProvenance,
            controlWorkloads);
        return new(definition, MaterializationDefinitionValidator.Validate(definition));
    }

    ImmutableArray<MaterializationSourceRequirement> CreateRelationRebuildSources(
        MaterializationUpdatePolicy policy,
        AuthoringBounds bounds)
    {
        var inputs = MaterializationSourceAcquisitionCatalog.GetInputs(plan);
        var sources = ImmutableArray.CreateBuilder<MaterializationSourceRequirement>(inputs.Length);
        var readLimits = ReadLimits(bounds);
        foreach (var input in inputs)
        {
            if (!MaterializationSourceAcquisitionCatalog.TryGetReadCapability(plan, input, out var readCapability))
            {
                throw new InvalidOperationException(
                    $"Compiled Relations acquisition input '{input.Value}' has no materialization read projection.");
            }

            var readGuarantees = RequiredGuarantees(policy, readCapability);
            ImmutableArray<MaterializationGuaranteeKind> continuationGuarantees = policy.Consistency switch
            {
                MaterializationConsistencyKind.CoordinatedSnapshot =>
                    [MaterializationGuaranteeKind.StableOrdering, MaterializationGuaranteeKind.CoordinatedSnapshot],
                MaterializationConsistencyKind.Reconciliation =>
                    [MaterializationGuaranteeKind.StableOrdering, MaterializationGuaranteeKind.Reconciliation],
                _ => [MaterializationGuaranteeKind.StableOrdering]
            };

            sources.Add(new(
                input,
                [
                    new(
                        new($"{input.Value}/read"),
                        readCapability,
                        readGuarantees,
                        readLimits,
                        MaterializationSynchronizationMode.Rebuild),
                    new(
                        new($"{input.Value}/continuation"),
                        MaterializationCapabilityKind.SourceContinuation,
                        continuationGuarantees,
                        [],
                        MaterializationSynchronizationMode.Rebuild)
                ]));
        }

        return sources.MoveToImmutable();
    }

    ImmutableArray<MaterializationSourceRequirement> CreateRelationBaselineCatchUpSources(
        MaterializationUpdatePolicy policy,
        BaselineCatchUpAuthoringBounds bounds)
    {
        var inputs = MaterializationSourceAcquisitionCatalog.GetInputs(plan);
        var rootInputs = plan.InputContract.Sources
            .Where(static source => source.Role == RelationQuerySourceInputRole.RelationRoot)
            .Select(static source => source.Input.Id)
            .ToHashSet();
        var sources = ImmutableArray.CreateBuilder<MaterializationSourceRequirement>(inputs.Length);
        foreach (var input in inputs)
        {
            if (!MaterializationSourceAcquisitionCatalog.TryGetReadCapability(plan, input, out var readCapability))
            {
                throw new InvalidOperationException(
                    $"Compiled Relations acquisition input '{input.Value}' has no materialization read projection.");
            }

            var capabilities = ImmutableArray.CreateBuilder<MaterializationCapabilityRequirement>(4);
            capabilities.Add(new(
                id: new($"{input.Value}/read"),
                capability: readCapability,
                guarantees: RequiredGuarantees(policy, readCapability),
                operatingLimits: ReadLimits(bounds.Read),
                modes: MaterializationSynchronizationMode.All));
            capabilities.Add(new(
                id: new($"{input.Value}/continuation"),
                capability: MaterializationCapabilityKind.SourceContinuation,
                guarantees: [MaterializationGuaranteeKind.StableOrdering],
                operatingLimits: [],
                modes: MaterializationSynchronizationMode.Rebuild));
            capabilities.Add(new(
                id: new($"{input.Value}/changes"),
                capability: MaterializationCapabilityKind.SourceChangeDelivery,
                guarantees:
                [
                    .. RequiredGuarantees(policy, MaterializationCapabilityKind.SourceChangeDelivery),
                    MaterializationGuaranteeKind.CompleteMutationDelivery,
                    MaterializationGuaranteeKind.BeforeImage
                ],
                operatingLimits:
                [
                    new(MaterializationLimitKind.ChangeItems, bounds.Change.MaximumItems),
                    new(MaterializationLimitKind.ReadBytes, bounds.Change.MaximumBytes)
                ],
                modes: MaterializationSynchronizationMode.All));
            if (rootInputs.Contains(input)
                && readCapability != MaterializationCapabilityKind.SourceParameterizedPredicateQuery)
            {
                capabilities.Add(new(
                    id: new($"{input.Value}/inverse"),
                    capability: MaterializationCapabilityKind.SourceParameterizedPredicateQuery,
                    guarantees: RequiredGuarantees(
                        policy,
                        MaterializationCapabilityKind.SourceParameterizedPredicateQuery),
                    operatingLimits: ReadLimits(bounds.Read),
                    modes: MaterializationSynchronizationMode.Incremental));
            }

            sources.Add(new(
                input,
                capabilities.Count == capabilities.Capacity
                    ? capabilities.MoveToImmutable()
                    : capabilities.ToImmutable()));
        }

        return sources.MoveToImmutable();
    }

    static ImmutableArray<MaterializationCapabilityRequirement> CreateGenerationalIndexTarget(
        MaterializationUpdatePolicy policy,
        AuthoringBounds bounds)
    {
        Dictionary<MaterializationCapabilityKind, MaterializationSynchronizationMode> modesByCapability = [];
        foreach (var mode in EnumerateModes(policy.SupportedModes))
        {
            foreach (var capability in MaterializationDefinitionValidator.GetRequiredTargetCapabilities(policy, mode))
            {
                modesByCapability[capability] = modesByCapability.GetValueOrDefault(capability) | mode;
            }
        }

        var requirements = ImmutableArray.CreateBuilder<MaterializationCapabilityRequirement>(modesByCapability.Count);
        foreach (var (capability, modes) in modesByCapability.OrderBy(static pair => TargetId(pair.Key), StringComparer.Ordinal))
        {
            requirements.Add(new(
                new(TargetId(capability)),
                capability,
                RequiredGuarantees(policy, capability),
                capability is MaterializationCapabilityKind.TargetBulkUpsert
                    or MaterializationCapabilityKind.TargetBulkDelete
                    or MaterializationCapabilityKind.TargetPerItemOutcomes
                    ? WriteLimits(bounds)
                    : [],
                modes));
        }

        return requirements.MoveToImmutable();
    }

    static ImmutableArray<MaterializationGuaranteeKind> RequiredGuarantees(
        MaterializationUpdatePolicy policy,
        MaterializationCapabilityKind capability) =>
        [.. MaterializationDefinitionValidator.GetRequiredGuarantees(policy, capability)];

    static ImmutableArray<MaterializationOperatingLimit> ReadLimits(AuthoringBounds bounds) =>
    [
        new(MaterializationLimitKind.ReadItems, bounds.MaximumItems),
        new(MaterializationLimitKind.ReadBytes, bounds.MaximumBytes)
    ];

    static ImmutableArray<MaterializationOperatingLimit> WriteLimits(AuthoringBounds bounds) =>
    [
        new(MaterializationLimitKind.WriteItems, bounds.MaximumItems),
        new(MaterializationLimitKind.WriteBytes, bounds.MaximumBytes)
    ];

    static IEnumerable<MaterializationSynchronizationMode> EnumerateModes(
        MaterializationSynchronizationMode modes)
    {
        if ((modes & MaterializationSynchronizationMode.Rebuild) != 0)
        {
            yield return MaterializationSynchronizationMode.Rebuild;
        }
        if ((modes & MaterializationSynchronizationMode.Incremental) != 0)
        {
            yield return MaterializationSynchronizationMode.Incremental;
        }
    }

    static string TargetId(MaterializationCapabilityKind capability) => capability switch
    {
        MaterializationCapabilityKind.TargetGenerationIsolation => "target/isolation",
        MaterializationCapabilityKind.TargetBulkUpsert => "target/upsert",
        MaterializationCapabilityKind.TargetBulkDelete => "target/delete",
        MaterializationCapabilityKind.TargetPerItemOutcomes => "target/outcomes",
        MaterializationCapabilityKind.TargetSeal => "target/seal",
        MaterializationCapabilityKind.TargetValidation => "target/validation",
        MaterializationCapabilityKind.TargetFencedPromotion => "target/promotion",
        MaterializationCapabilityKind.TargetGenerationAbandonment => "target/abandonment",
        MaterializationCapabilityKind.TargetRetirement => "target/retirement",
        MaterializationCapabilityKind.TargetCleanup => "target/cleanup",
        _ => throw new ArgumentOutOfRangeException(
            nameof(capability),
            capability,
            "The generational index target profile does not support this capability.")
    };

    void EnsureSourcesUnset()
    {
        if (explicitSources is not null
            || relationRebuildBounds is not null
            || relationBaselineCatchUpBounds is not null)
        {
            throw new InvalidOperationException("Materialization source requirements are already configured.");
        }
    }

    void EnsureTargetUnset()
    {
        if (explicitTargetCapabilities is not null || generationalIndexBounds is not null)
        {
            throw new InvalidOperationException("Materialization target requirements are already configured.");
        }
    }

    static void EnsureUnset<T>(T? value, string message) where T : class
    {
        if (value is not null)
        {
            throw new InvalidOperationException(message);
        }
    }

    static InvalidOperationException Missing(string declaration, string method) =>
        new($"Materialization authoring requires {declaration}; call {method} before Build.");

    readonly record struct AuthoringBounds(long MaximumItems, long MaximumBytes)
    {
        public static AuthoringBounds Create(long maximumItems, long maximumBytes) => new(
            MaterializationContract.RequirePortablePositiveBound(maximumItems, nameof(maximumItems)),
            MaterializationContract.RequirePortablePositiveBound(maximumBytes, nameof(maximumBytes)));
    }

    readonly record struct BaselineCatchUpAuthoringBounds(
        AuthoringBounds Read,
        AuthoringBounds Change);
}

/// <summary>Canonical materialization definition and authoritative validation produced by one authoring terminal.</summary>
public sealed class MaterializationDefinitionAuthoringResult
{
    internal MaterializationDefinitionAuthoringResult(
        MaterializationDefinition definition,
        DocumentValidationResult validation)
    {
        Definition = definition;
        Validation = validation;
    }

    /// <summary>Admits the declaration and prepares its contributor-to-root impact plan.</summary>
    /// <param name="policy">Explicit impact strategies and bounds.</param>
    /// <returns>One prepared declaration shared by native binding and target preparation.</returns>
    /// <exception cref="ArgumentException">The declaration or impact policy cannot be admitted.</exception>
    public PreparedMaterialization Prepare(MaterializationImpactPlanningPolicy policy) => new(CreateDocument(), policy);

    /// <summary>Canonical immutable materialization definition.</summary>
    public MaterializationDefinition Definition { get; }

    /// <summary>Authoritative canonical definition validation.</summary>
    public DocumentValidationResult Validation { get; }

    /// <summary>Whether the canonical definition passed semantic validation.</summary>
    public bool IsValid => Validation.IsValid;

    /// <summary>Creates a validated, fingerprinted current-version persistence envelope.</summary>
    /// <returns>A canonical materialization document containing <see cref="Definition"/>.</returns>
    /// <exception cref="ArgumentException"><see cref="Definition"/> fails canonical validation.</exception>
    /// <exception cref="InvalidOperationException">Definition content has no canonical JSON representation.</exception>
    /// <exception cref="NotSupportedException">Definition content contains an unsupported runtime value.</exception>
    public MaterializationDocument CreateDocument() => MaterializationDocument.FromDefinition(Definition);
}
