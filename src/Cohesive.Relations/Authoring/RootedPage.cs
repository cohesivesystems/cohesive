using System.Collections.Immutable;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Diagnostics;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;

// The adapter can combine ready lookups without exposing admission internals to applications.
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Cohesive.Adapters.Postgres")]

namespace Cohesive.Relations.Authoring;

/// <summary>A lookup that can invalidate a root, including a missing target or an empty child set.</summary>
/// <remarks>Use target identity for forward edges and owner identity for inverse edges.
/// Scope persisted keys to this relation revision and partition.</remarks>
public readonly record struct RootDependency(string Root, RelationQueryInputId Input, string Key);

/// <summary>Lookup into the root set or persisted dependency index for one change image.</summary>
/// <param name="Input">Acquisition input in the exact compiled relation.</param>
/// <param name="Shape">Semantic shape of the change image.</param>
/// <param name="Direction">Null for a root, otherwise the traversal from its parent.</param>
/// <param name="Key">Owner reference for inverse traversals, observation identity otherwise.</param>
public sealed record RootedChangeRoute(RelationQueryInputId Input, QualifiedShapeId Shape,
    RelationshipTraversalDirection? Direction, FieldPath Key);

/// <summary>Independent bounds on supplied roots, rows per acquired source, dependency pairs, execution
/// and simultaneous provider calls. Increase concurrency only for readers safe to overlap.</summary>
public sealed record RootedPageLimits(int Roots, int SourceRows, int Dependencies,
    int ExecutionRows = 100_000, int ConcurrentReads = 1);

/// <summary>Successful mapped page and the lookup keys to replace alongside its documents.</summary>
public sealed record RootedPage<TResult>(
    IReadOnlyList<TResult> Rows,
    IReadOnlyCollection<RootDependency> Dependencies,
    IReadOnlyCollection<string> RootIds);

/// <summary>Provider bindings for complete, bounded lookups on a single rooted traversal tree.</summary>
public sealed class RootedPageSources
{
    internal readonly record struct Lookup(Type Type, string[] Keys);
    internal delegate Task<Action<RelationQueryInMemorySources>[]> Read(int limit, Lookup[] requests, CancellationToken token);
    internal readonly Dictionary<Type, Read> Readers = [];

    /// <summary>Reads all matching rows by target ID or inverse owner ID. Throw on incomplete reads.
    /// Use global string row identities and enforce a provider-side limit with overflow detection.</summary>
    public RootedPageSources Bind<T>(Func<IReadOnlyList<string>, CancellationToken, Task<T[]>> read) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(read);
        Readers.Add(typeof(T), async (limit, requests, token) =>
        {
            var keys = requests.Single().Keys;
            T[] rows = keys.Length == 0 ? [] : await read(keys, token).ConfigureAwait(false);
            if (rows.Length > limit)
                throw new InvalidOperationException($"Reader for {typeof(T)} exceeded the source row limit.");
            return [sources => sources.Bind(rows)];
        });
        return this;
    }
}

public sealed partial class RootedRelation<TResult>
{
    // Only immutable shape/identity resolution is used here. Page bindings are never shared.
    readonly Lazy<RelationQueryInMemorySources> changeAdmission;
    ImmutableDictionary<QualifiedShapeId, RootedChangeRoute> changeRoutes = ImmutableDictionary<QualifiedShapeId, RootedChangeRoute>.Empty;

    /// <summary>Canonical traversal input used in dependency persistence and reverse lookup.</summary>
    public RelationQueryInputId TraversalInput<T>() where T : class
    {
        if (!sourceTypes.TryGetValue(typeof(T), out var shape))
            throw new ArgumentException($"Unknown source type {typeof(T)}.");
        var matches = Plan.InputContract.Traversals.Where(t => t.ResultShape == shape).Take(2).ToArray();
        if (matches.Length != 1)
            throw new ArgumentException($"Expected exactly one traversal for {typeof(T)}. " +
                (matches.Length == 0 ? "No traversal produces this type." : "Multiple traversals produce this type."));
        return matches[0].Input.Id;
    }

    /// <summary>Resolves the lookup used by change admission without reading a source row.</summary>
    /// <typeparam name="T">Row type unique across roots and traversals, including self-references.</typeparam>
    /// <returns>The canonical input and key required on each available image.</returns>
    /// <exception cref="ArgumentException">The type is absent or selects multiple inputs.</exception>
    /// <exception cref="InvalidOperationException">The input has no unambiguous string identity.</exception>
    public RootedChangeRoute ChangeRoute<T>() where T : class => ChangeRoute(typeof(T));

    internal RootedChangeRoute ChangeRoute(Type type)
    {
        if (!sourceTypes.TryGetValue(type, out var shape))
            throw new ArgumentException($"Unknown source type {type}.");
        return ImmutableInterlocked.GetOrAdd(ref changeRoutes, shape,
            static (id, admission) => admission.Value.ChangeRoute(id), changeAdmission);
    }

    /// <summary>Extracts distinct lookup keys from change images using the same identity and owner
    /// fields as page admission. Supply both images for moves, only the surviving image for inserts or deletes.</summary>
    public string[] ChangeKeys<T>(T? before, T? after) where T : class
    {
        var route = ChangeRoute<T>();
        return LookupKeys(before, after, route.Direction == RelationshipTraversalDirection.Inverse ? route.Key : null);
    }

    /// <summary>Resolve a rebuilding revision's lookup on the same source shape. A null owner
    /// path selects observation identity. An inverse edge selects the owner from both images.</summary>
    public string[] LookupKeys<T>(T? before, T? after, FieldPath? ownerPath) where T : class
    {
        if (before is null && after is null)
            throw new ArgumentException("At least one change image is required.");
        if (!sourceTypes.TryGetValue(typeof(T), out var shape))
            throw new ArgumentException($"Unknown source type {typeof(T)}.");
        var root = shape == Plan.InputContract.Sources.Single().Shape;
        var admission = changeAdmission.Value;
        return new[] { before, after }.OfType<T>()
            .Select(row => admission.ChangeKey(shape, root, row, ownerPath)).Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Hydrates one caller-selected page using the compiled relationships, then evaluates the original relation.
    /// Accepts one root and a distinct CLR type per traversal. A failed read or evaluation never returns a partial page.</summary>
    public Task<RootedPage<TResult>> ReadPageAsync<TRoot>(
        IEnumerable<TRoot> roots, RootedPageSources bindings, RootedPageLimits limits,
        CancellationToken cancellationToken = default) where TRoot : notnull =>
        ReadPageAsync(roots, bindings, limits, null, cancellationToken);

    // Only a storage adapter with its own reverse lookup may omit dependency records.
    // Omission never changes source admission, downstream ownership or the page budget.
    internal async Task<RootedPage<TResult>> ReadPageAsync<TRoot>(
        IEnumerable<TRoot> roots, RootedPageSources bindings, RootedPageLimits limits,
        Func<RelationQueryInputId, bool>? retainDependency, CancellationToken cancellationToken) where TRoot : notnull
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limits.Roots);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limits.SourceRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limits.Dependencies);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limits.ExecutionRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limits.ConcurrentReads);
        cancellationToken.ThrowIfCancellationRequested();
        var contract = Plan.InputContract;
        if (contract.Sources.Length != 1 || !sourceTypes.TryGetValue(typeof(TRoot), out var shape)
            || shape != contract.Sources[0].Shape)
            throw new ArgumentException("Supply the single authored root type.", nameof(roots));

        var probe = ProbeTypedPages ? typedPlan.Value : null;
        if (probe is not null && NeedsEvaluationTelemetry)
            throw new NotSupportedException("Typed probe does not emit evaluation telemetry.");
        var sources = new RelationQueryInMemorySources(Plan, sourceTypes, limits.ExecutionRows, prepareScalarReaders: true)
            { CaptureProbeRows = probe is not null }
            .WithRequirementGapPolicy(RelationRequirementGapPolicy.OptionalNull);
        var rootShape = sources.RootShape;
        var identities = new HashSet<string>();
        var rootBinding = contract.Sources[0].Binding;
        TypedRows? rawRoots = null;
        ImmutableArray<(string Id, ObservationValue Value)> admittedRoots = [];
        if (probe is not null)
        {
            rawRoots = probe.Read(rootBinding, roots.Cast<object>(), limits.Roots, cancellationToken);
            identities.UnionWith(rawRoots.Positions.Keys);
        }
        else
        {
            var identity = sources.DefaultRootIdentity;
            var capacity = roots switch { TRoot[] array => array.Length, List<TRoot> list => list.Count, _ => 0 };
            var admit = RootedInputAdmission<TRoot>.PrepareValue(rootShape, capacity <= limits.Roots ? capacity : 0);
            var rootRows = ImmutableArray.CreateBuilder<(string Id, ObservationValue Value)>(
                capacity <= limits.Roots ? capacity : 0);
            foreach (var root in roots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rootRows.Count == limits.Roots)
                    throw new ArgumentException("Root page exceeds its row limit.", nameof(roots));
                var row = admit(root);
                row.TryGetProperty(identity, out var key);
                var id = RelationQueryEvaluationBuilder.RequireRootIdentity(key, identity);
                if (!identities.Add(id))
                    throw new ArgumentException("Duplicate root identity.", nameof(roots));
                rootRows.Add((id, row));
            }

            admittedRoots = rootRows.DrainToImmutable();
        }
        var inputs = new Dictionary<ValueBindingId, PageInput> { [rootBinding] = new(admittedRoots, null, rawRoots) };
        List<RootDependency>? dependencies = null;
        var dependencyCount = 0;
        var pending = contract.Traversals.ToList();
        var readers = new Dictionary<Type, RootedPageSources.Read>(bindings.Readers);
        if (pending.Count != readers.Count || pending.Select(t => t.ResultShape).Distinct().Count() != pending.Count
            || readers.Keys.Any(type => !sourceTypes.TryGetValue(type, out var bound)
                || !pending.Any(edge => edge.ResultShape == bound)))
            throw new ArgumentException("Bind exactly one distinct CLR type per traversal.", nameof(bindings));
        var types = readers.Keys.ToDictionary(type => sourceTypes[type]);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A provider may handle multiple independent requests in one call. Group only
            // ready edges, never a lookup that depends on another result in this batch.
            var groups = pending.Where(t => inputs.ContainsKey(t.From))
                .GroupBy(t => readers[types[t.ResultShape]]).Take(limits.ConcurrentReads).ToArray();
            if (groups.Length == 0)
                throw new NotSupportedException("Page reads require a rooted traversal tree.");

            var batch = groups.Select(group => (Read: group.Key, Items: group.Select(Prepare).ToArray())).ToArray();
            var admissions = await Task.WhenAll(batch.Select(b => b.Read(limits.SourceRows,
                b.Items.Select(item => item.Lookup).ToArray(), cancellationToken))).ConfigureAwait(false);
            for (var i = 0; i < batch.Length; i++)
            {
                var items = batch[i].Items;
                for (var j = 0; j < items.Length; j++)
                {
                    admissions[i][j](sources);
                    Attach(items[j].Edge, items[j].Requests);
                    pending.Remove(items[j].Edge);
                }
            }
        }

        (RelationQueryTraversalInputContract Edge, RootedPageSources.Lookup Lookup, Dictionary<string, PageOwners> Requests)
            Prepare(RelationQueryTraversalInputContract edge)
        {
            var retain = retainDependency?.Invoke(edge.Input.Id) ?? true;
            // One request map per input. Its owners already identify unique (input, key, root)
            // triples, including repeated visits to an absent target.
            var requests = new Dictionary<string, PageOwners>();
            var inverse = edge.Input.Direction == RelationshipTraversalDirection.Inverse;
            var parents = inputs[edge.From];
            for (var i = 0; i < parents.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = inverse ? parents.Id(i) : parents.Typed is { } raw
                    ? probe!.Key(edge.Result, raw.Values[i]) : Reference(parents.Rows[i].Value, edge);
                if (key is null)
                    continue;
                var owners = parents.Owners(i);
                Request(key, owners.First);
                if (owners.Others is { } others)
                    foreach (var root in others)
                        Request(key, root);
            }

            void Request(string key, string root)
            {
                if (!requests.TryGetValue(key, out var owners))
                    requests.Add(key, new(root));
                else if (owners.First == root)
                    return;
                else if (owners.Others is null)
                    requests[key] = new(owners.First, [root]);
                else if (!owners.Others.Add(root))
                    return;

                if (dependencyCount == limits.Dependencies)
                    throw new InvalidOperationException("Page dependency limit exceeded.");
                dependencyCount++;
                if (retain)
                    (dependencies ??= []).Add(new(root, edge.Input.Id, key));
            }

            return (edge, new(types[edge.ResultShape], requests.Keys.Order(StringComparer.Ordinal).ToArray()), requests);
        }

        void Attach(RelationQueryTraversalInputContract edge, Dictionary<string, PageOwners> requests)
        {
            var inverse = edge.Input.Direction == RelationshipTraversalDirection.Inverse;
            var raw = probe?.Read(edge.Result, sources.ProbeRows!, Math.Min(limits.ExecutionRows, limits.SourceRows), cancellationToken);
            sources.ProbeRows = null;
            var rows = raw is null ? sources.Snapshot(edge.Input.Id) : [];
            var owners = new PageOwners[raw?.Values.Count ?? rows.Length];
            for (var i = 0; i < owners.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = raw is null
                    ? inverse ? Reference(rows[i].Value, edge) : rows[i].Id
                    : inverse ? probe!.Key(edge.Result, raw.Values[i]) : raw.Id(raw.Values[i]);
                if (key is null || !requests.TryGetValue(key, out var affected))
                    throw new InvalidOperationException($"Reader for {edge.Input.Id.Value} returned a row outside its requested keys.");
                owners[i] = affected;
            }
            inputs.Add(edge.Result, new(rows, owners, raw));
        }

        IReadOnlyCollection<RootDependency> retained = dependencies is null ? [] : dependencies;
        if (probe is not null)
            return new(probe.Project(inputs, limits.ExecutionRows, cancellationToken), retained, identities);
        // Validate source coverage and placement even when projection bypasses the interpreter.
        var prepared = sources.PrepareEvaluation(Definition);
        // Reuse the admitted page on fallback. Neither provider reads nor dependencies are replayed.
        if (!NeedsEvaluationTelemetry && independent.Value?.TryProject(inputs, limits.ExecutionRows, cancellationToken) is { } projected)
        {
            var documents = new TResult[projected.Length];
            for (var i = 0; i < projected.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                documents[i] = ToDto(projected[i]);
            }
            return new(documents, retained, identities);
        }

        // Only canonical evaluation needs portable, sorted evidence. Reuse validated
        // observations so fallback never re-enumerates roots or reads CLR members again.
        var evaluator = prepared.Bind();
        var supplied = admittedRoots.Select(r => new RelationQuerySuppliedRoot(r.Id, rootShape.QualifiedId, r.Value.Fields!));
        var evaluation = new RelationQueryEvaluationBuilder(Definition, new(Guid.NewGuid().ToString("N")))
            .Supply(supplied).Build();
        var outcome = await evaluator.EvaluateAsync(evaluation, cancellationToken).ConfigureAwait(false);
        if (!outcome.IsSuccessful)
            throw new InvalidOperationException($"Page evaluation failed: {outcome.Status}. " +
                string.Join(" ", outcome.Diagnostics.Select(d => d.Message)));
        return new(Materialize(outcome, cancellationToken), retained, identities);
    }

    readonly record struct PageOwners(string First, HashSet<string>? Others = null)
    {
        public string Single() => Others is null ? First
            : throw new InvalidOperationException("A direct child must belong to exactly one root.");
    }

    // Keep the admitted snapshot authoritative. Only traversal owners need parallel storage.
    sealed class PageInput(ImmutableArray<(string Id, ObservationValue Value)> rows, PageOwners[]? owners, TypedRows? typed = null)
    {
        public ImmutableArray<(string Id, ObservationValue Value)> Rows => rows;
        public TypedRows? Typed => typed;
        public int Count => typed?.Values.Count ?? rows.Length;
        public string Id(int i) => typed is null ? rows[i].Id : typed.Id(typed.Values[i]);
        public PageOwners Owners(int index) => owners is null ? new(Id(index)) : owners[index];
    }

    static string? Reference(ObservationValue value, RelationQueryTraversalInputContract edge)
    {
        if (!value.TryGetField(edge.Definition.SourceReference, out var key) || key.Kind == ObservationValueKind.Null)
            return null;
        if (key.Kind != ObservationValueKind.String || string.IsNullOrWhiteSpace(key.String))
            throw new NotSupportedException("Page reads require scalar string relationship keys.");
        return key.String;
    }
}
