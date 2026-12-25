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
        return LookupKeys(before, after, ChangeOwner<T>());
    }

    internal FieldPath? ChangeOwner<T>() where T : class
    {
        var route = ChangeRoute<T>();
        return route.Direction == RelationshipTraversalDirection.Inverse ? route.Key : null;
    }

    /// <summary>Resolve a rebuilding revision's lookup on the same source shape. A null owner
    /// path selects observation identity. An inverse edge selects the owner from both images.</summary>
    public string[] LookupKeys<T>(T? before, T? after, FieldPath? ownerPath) where T : class
    {
        if (before is null && after is null)
            throw new ArgumentException("At least one change image is required.");
        var read = PrepareLookup<T>(ownerPath);
        if (before == null) return [read(after!)];
        var first = read(before);
        if (after == null) return [first];
        var last = read(after);
        return first == last ? [first] : [first, last];
    }

    internal Func<T, string> PrepareLookup<T>(FieldPath? ownerPath) where T : class
    {
        if (!sourceTypes.TryGetValue(typeof(T), out var shape))
            throw new ArgumentException($"Unknown source type {typeof(T)}.");
        var root = shape == Plan.InputContract.Sources.Single().Shape;
        return changeAdmission.Value.PrepareChangeKey<T>(shape, root, ownerPath);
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
        Func<RelationQueryInputId, bool>? retainDependency, CancellationToken cancellationToken,
        ProjectionCache? prior = null, ProjectionCache? next = null, InputEdit? edit = null,
        Action<ObservationValue>? captureSingle = null) where TRoot : notnull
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

        var typed = next is null && captureSingle is null && ProbeTypedPages && !NeedsEvaluationTelemetry ? typedPlan.Value : null;
        if (RequireDirect && typed is null)
            throw new InvalidOperationException("Benchmark requires an eligible typed page plan.");
        var sources = new RelationQueryInMemorySources(Plan, sourceTypes, limits.ExecutionRows, prepareScalarReaders: true)
            { CompactSnapshots = typed is not null }
            .WithRequirementGapPolicy(RelationRequirementGapPolicy.OptionalNull);
        var rootShape = sources.RootShape;
        var identity = sources.DefaultRootIdentity;
        var identityKey = new SnapshotKey(typed is null ? null : ObservationLayout.Create(rootShape), identity);
        var capacity = roots switch { TRoot[] array => array.Length, List<TRoot> list => list.Count, _ => 0 };
        var identities = new HashSet<string>(Math.Min(capacity, 128), StringComparer.Ordinal);
        var admit = RootedInputAdmission<TRoot>.PrepareValue(rootShape, capacity <= limits.Roots ? capacity : 0, typed is not null);
        var rootRows = ImmutableArray.CreateBuilder<(string Id, ObservationValue Value)>(
            capacity <= limits.Roots ? capacity : 0);
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rootRows.Count == limits.Roots)
                throw new ArgumentException("Root page exceeds its row limit.", nameof(roots));
            var row = admit(root);
            identityKey.TryRead(row, out var key);
            var id = RelationQueryEvaluationBuilder.RequireRootIdentity(key, identity);
            if (!identities.Add(id))
                throw new ArgumentException("Duplicate root identity.", nameof(roots));
            rootRows.Add((id, row));
        }

        var admittedRoots = rootRows.DrainToImmutable();
        var inputs = new Dictionary<ValueBindingId, PageInput> { [contract.Sources[0].Binding] = new(new AdmittedRows(admittedRoots), null) };
        List<RootDependency>? dependencies = null;
        var dependencyCount = 0;
        var pending = contract.Traversals.ToList();
        var readers = new Dictionary<Type, RootedPageSources.Read>(bindings.Readers);
        if (!ValidPageReaders(readers))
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

            var batch = groups.Select(group => (Read: group.Key,
                Items: (groups.Length == 1 ? Schedule(group) : group).Select(Prepare).ToArray())).ToArray();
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

        IEnumerable<RelationQueryTraversalInputContract> Schedule(
            IGrouping<RootedPageSources.Read, RelationQueryTraversalInputContract> group)
        {
            // Only split a sole first provider when it already has another batch alongside
            // independent readers. Moving terminal requests there must not add a round trip.
            if (inputs.Count != 1 || limits.ConcurrentReads == 1
                || group.Count() < 2 || group.Count() == pending.Count)
                return group;

            var ready = group.Select(edge => edge.Result).ToHashSet();
            HashSet<ValueBindingId> parents = [];
            HashSet<RootedPageSources.Read> next = [];
            foreach (var edge in pending)
            {
                if (!ready.Contains(edge.From)) continue;
                parents.Add(edge.From);
                next.Add(readers[types[edge.ResultShape]]);
            }
            return next.Count > 1 && next.Count <= limits.ConcurrentReads && next.Contains(group.Key)
                ? group.Where(edge => parents.Contains(edge.Result)) : group;
        }

        static string[] SortedKeys(IEnumerable<string> distinctKeys)
        {
            // Both sources already enforce ordinal uniqueness. Each reader owns
            // its copy, so sorting needs neither stable ties nor a second buffer.
            var keys = distinctKeys.ToArray();
            Array.Sort(keys, StringComparer.Ordinal);
            return keys;
        }

        (RelationQueryTraversalInputContract Edge, RootedPageSources.Lookup Lookup, Dictionary<string, PageOwners>? Requests)
            Prepare(RelationQueryTraversalInputContract edge)
        {
            var retain = retainDependency?.Invoke(edge.Input.Id) ?? true;
            var inverse = edge.Input.Direction == RelationshipTraversalDirection.Inverse;
            // A direct inverse edge requests each admitted root exactly once, even
            // when it has no children. Null requests tells Attach to use the root set.
            if (prior is null && next is null && inverse && edge.From == contract.Sources[0].Binding && !retain)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (identities.Count > limits.Dependencies - dependencyCount)
                    throw new InvalidOperationException("Page dependency limit exceeded.");
                dependencyCount += identities.Count;
                return (edge, new(types[edge.ResultShape], SortedKeys(identities)), null);
            }

            var parents = inputs[edge.From];
            var reference = inverse ? default : SnapshotKey.ForPath(parents.Rows.Layout, edge.Definition.SourceReference);
            // One lookup key at most per parent. Bound the reservation for sparse
            // references and large batches whose parents share just a few keys.
            var requests = new Dictionary<string, PageOwners>(Math.Min(parents.Rows.Length, 128));
            for (var i = 0; i < parents.Rows.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parent = parents.Rows[i];
                var key = inverse ? parent.Id : Reference(parent.Value, edge, reference);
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

            var missing = prior is not null && prior.Inputs.TryGetValue(edge.Input.Id, out var cached)
                ? requests.Keys.Where(key => !cached.Keys.Contains(key))
                : requests.Keys.AsEnumerable();
            return (edge, new(types[edge.ResultShape], SortedKeys(missing)), requests);
        }

        void Attach(RelationQueryTraversalInputContract edge, Dictionary<string, PageOwners>? requests)
        {
            var inverse = edge.Input.Direction == RelationshipTraversalDirection.Inverse;
            var rows = sources.PageRows(edge.Input.Id);
            if (requests is not null && prior is not null && prior.Inputs.TryGetValue(edge.Input.Id, out var cached))
            {
                var refreshed = RefreshInput(edge, cached, edit, requests, rows.Materialize(), limits, cancellationToken);
                sources.SetAdmittedTraversal(edge.Input.Id, refreshed);
                rows = sources.PageRows(edge.Input.Id);
            }
            if (next is not null && requests is not null)
                next.Inputs.Add(edge.Input.Id, new(requests.Keys.ToHashSet(StringComparer.Ordinal), new(rows.Materialize())));
            var reference = inverse ? SnapshotKey.ForPath(rows.Layout, edge.Definition.SourceReference) : default;
            // Inverse rows feed collection grouping. Forward owners are consumed
            // only by downstream edges, which must still be pending at this point.
            var needsOwners = inverse;
            if (!inverse)
            {
                foreach (var child in pending)
                {
                    if (child.From != edge.Result) continue;
                    needsOwners = true;
                    break;
                }
            }
            var owners = needsOwners ? new PageOwners[rows.Length] : Array.Empty<PageOwners>();
            for (var i = 0; i < rows.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (id, value) = rows[i];
                var key = inverse ? Reference(value, edge, reference) : id;
                PageOwners affected;
                if (requests is null && key is not null && identities.Contains(key))
                    affected = new(key);
                else if (requests is null || key is null || !requests.TryGetValue(key, out affected))
                    throw new InvalidOperationException($"Reader for {edge.Input.Id.Value} returned a row outside its requested keys.");
                if (needsOwners) owners[i] = affected;
            }
            inputs.Add(edge.Result, new(rows, owners));
        }

        IReadOnlyCollection<RootDependency> retained = dependencies is null ? [] : dependencies;
        // Validate source coverage and placement even when projection bypasses the interpreter.
        var prepared = sources.PrepareEvaluation(Definition);
        // Reuse the admitted page on fallback. Neither provider reads nor dependencies are replayed.
        if (!NeedsEvaluationTelemetry &&
            independent.Value?.TryProject(inputs, limits.ExecutionRows, cancellationToken, typed, this, prior, next, captureSingle) is { } documents)
            return new(documents, retained, identities);

        if (RequireDirect)
            throw new InvalidOperationException("Benchmark encountered a page requiring general evaluation.");
        // A declined fast path may have filled a partial cache.
        if (next is not null)
        {
            next.Orders.Clear();
            next.Reused = 0;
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

    bool ValidPageReaders(Dictionary<Type, RootedPageSources.Read> readers)
    {
        var edges = Plan.InputContract.Traversals;
        return readers.Count == edges.Length && edges.Select(t => t.ResultShape).Distinct().Count() == edges.Length
            && readers.Keys.All(type => sourceTypes.TryGetValue(type, out var bound)
                && edges.Any(t => t.ResultShape == bound));
    }

    readonly record struct PageOwners(string First, HashSet<string>? Others = null)
    {
        public string Single() => Others is null ? First
            : throw new InvalidOperationException("A direct child must belong to exactly one root.");
    }

    // Keep the admitted snapshot authoritative. Only consumers of ownership need parallel storage.
    sealed class PageInput(AdmittedRows rows, PageOwners[]? owners)
    {
        public AdmittedRows Rows => rows;
        public PageOwners Owners(int index) => owners is null ? new(rows[index].Id) : owners[index];
    }

    static string? Reference(ObservationValue value, RelationQueryTraversalInputContract edge, SnapshotKey reference = default) =>
        reference.TryRead(value, edge.Definition.SourceReference, out var key) ? ReferenceKey(key) : null;

    static string? ReferenceKey(ObservationValue key)
    {
        if (key.Kind == ObservationValueKind.Null)
            return null;
        if (key.Kind != ObservationValueKind.String || string.IsNullOrWhiteSpace(key.String))
            throw new NotSupportedException("Page reads require scalar string relationship keys.");
        return key.String;
    }
}
