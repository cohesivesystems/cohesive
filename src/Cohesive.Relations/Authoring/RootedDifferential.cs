using System.Collections.Immutable;
using Cohesive.Model.Expressions;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Authoring;

public sealed partial class RootedRelation<TResult>
{
    /// <summary>Prepare incremental maintenance of this relation and optional document-level expressions.</summary>
    /// <typeparam name="TRoot">Immutable source record with the authored root identity.</typeparam>
    /// <param name="limits">Page bounds applied independently to each refreshed root.</param>
    /// <param name="where">Optional Boolean predicate over projected documents.</param>
    /// <param name="groupBy">Optional string key for counting visible documents.</param>
    /// <param name="sum">Optional Int64 contribution per visible document, requiring a group key.</param>
    /// <returns>An empty snapshot. Insert roots, then supply each source change in order.</returns>
    /// <exception cref="ArgumentException">Root or aggregate configuration is invalid.</exception>
    /// <exception cref="NotSupportedException">A selector cannot be differentiated.</exception>
    public RootedDifferential<TRoot, TResult> Differentiate<TRoot>(RootedPageLimits limits,
        Expr? where = null, Expr? groupBy = null, Expr? sum = null) where TRoot : class
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (ChangeRoute<TRoot>().Direction is not null || Plan.InputContract.Sources.Length != 1)
            throw new ArgumentException($"Expected the root type, received {typeof(TRoot)}.");
        if (sum is not null && groupBy is null)
            throw new ArgumentException("A sum requires a group key.", nameof(groupBy));
        return new(this, limits, where?.Differentiate(), groupBy?.Differentiate(), sum?.Differentiate());
    }
}

/// <summary>One atomic refresh. Both edits use literal string keys, including dots.</summary>
/// <typeparam name="TRoot">Immutable root record.</typeparam>
/// <typeparam name="TResult">Projected document type.</typeparam>
/// <param name="Next">Use this snapshot even when both edits are identities.</param>
/// <param name="Documents">Edit of the visible document map keyed by root identity.</param>
/// <param name="Groups">Edit of the aggregate map keyed by group.</param>
/// <param name="AffectedRoots">Invalidated roots, including deletions and unchanged results.</param>
public sealed record RootedUpdate<TRoot, TResult>(RootedDifferential<TRoot, TResult> Next,
    ObservationChange Documents, ObservationChange Groups, ImmutableArray<string> AffectedRoots)
    where TRoot : class where TResult : class
{
    /// <summary>Direct child rows whose canonical projection was reused after admission.</summary>
    public int ReusedChildProjections { get; internal init; }
}

/// <summary>Persistent reverse join index and cached symbolic expressions for a rooted relation.</summary>
/// <typeparam name="TRoot">Root records must remain immutable for the lifetime of every snapshot.</typeparam>
/// <typeparam name="TResult">Projected document type.</typeparam>
public sealed class RootedDifferential<TRoot, TResult> where TRoot : class where TResult : class
{
    readonly record struct Lookup(RelationQueryInputId Input, string Key);
    sealed record Entry(TRoot Root, RootedRelation<TResult>.ProjectionCache Cache, ImmutableArray<Lookup> Dependencies, DifferentialState? Predicate,
        DifferentialState? Key, DifferentialState? Amount);
    sealed record Snapshot(
        ImmutableDictionary<string, Entry> Roots,
        ImmutableDictionary<Lookup, ImmutableHashSet<string>> Owners,
        ImmutableDictionary<string, ObservationValue> Documents,
        ImmutableDictionary<string, ObservationValue> Groups);

    readonly RootedRelation<TResult> relation;
    readonly RootedPageLimits limits;
    readonly Snapshot snapshot;
    readonly Dictionary<string, string> identities;

    internal RootedDifferential(RootedRelation<TResult> relation, RootedPageLimits limits,
        ExprDifferential? predicate, ExprDifferential? key, ExprDifferential? amount)
    {
        this.relation = relation;
        this.limits = limits;
        identities = new(StringComparer.Ordinal);
        if (relation.Plan.Definition is RelationDefinition { Assembly: { } assembly })
            foreach (var collection in assembly.Collections)
            {
                var identity = collection.Fields.FirstOrDefault(f => f.Source == collection.Identity);
                if (identity is not null && identity.Target.TryGetDirectFieldName(out var childKey)
                    && collection.Target.TryGetDirectFieldName(out var field))
                    identities.Add(field, childKey);
            }
        Predicate = predicate;
        GroupKey = key;
        Contribution = amount;
        snapshot = new(ImmutableDictionary<string, Entry>.Empty,
            ImmutableDictionary<Lookup, ImmutableHashSet<string>>.Empty,
            ImmutableDictionary<string, ObservationValue>.Empty,
            ImmutableDictionary<string, ObservationValue>.Empty);
    }

    RootedDifferential(RootedDifferential<TRoot, TResult> prior, Snapshot next)
    {
        identities = prior.identities;
        relation = prior.relation;
        limits = prior.limits;
        Predicate = prior.Predicate;
        GroupKey = prior.GroupKey;
        Contribution = prior.Contribution;
        snapshot = next;
    }

    /// <summary>Compiled relation supplying join, filter and nested projection semantics.</summary>
    public RootedRelation<TResult> Relation => relation;
    /// <summary>Optional visibility expression.</summary>
    public ExprDifferential? Predicate { get; }
    /// <summary>Optional group membership expression.</summary>
    public ExprDifferential? GroupKey { get; }
    /// <summary>Optional summand expression.</summary>
    public ExprDifferential? Contribution { get; }
    /// <summary>Visible observations indexed by root identity.</summary>
    public ImmutableDictionary<string, ObservationValue> Documents => snapshot.Documents;
    /// <summary>Group records with Count and optional Sum, excluding empty groups.</summary>
    public ImmutableDictionary<string, ObservationValue> Groups => snapshot.Groups;

    /// <summary>Propagate a single insert, replacement, move or deletion. No snapshot changes on failure.</summary>
    /// <remarks>Supply complete, ordered changes, including both images for updates.
    /// Traversal inputs are retained. Readers supply only newly reachable keys.</remarks>
    /// <typeparam name="T">Root or unique traversal type.</typeparam>
    /// <param name="before">Prior row, null for insert. Supply the actual old image for moves.</param>
    /// <param name="after">New row, null for deletion.</param>
    /// <param name="sources">Traversal readers over one consistent post-change snapshot.</param>
    /// <param name="cancellationToken">Cancels before publication.</param>
    /// <returns>Advanced state and net edits, coalescing changes to shared groups.</returns>
    /// <exception cref="ArgumentException">Invalid image, root conflict or unknown route.</exception>
    /// <exception cref="InvalidOperationException">Admission, projection or selector evaluation failed.</exception>
    /// <exception cref="OverflowException">A final sum exceeds Int64.</exception>
    public async Task<RootedUpdate<TRoot, TResult>> ApplyAsync<T>(T? before, T? after,
        RootedPageSources sources, CancellationToken cancellationToken = default) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(sources);
        var route = relation.ChangeRoute<T>();
        if (before is null && after is null)
            throw new ArgumentException("At least one change image is required.");
        var inputEdit = relation.AdmitEdit(route, before, after);
        var roots = snapshot.Roots.ToBuilder();
        var owners = snapshot.Owners.ToBuilder();
        var documents = Documents.ToBuilder();
        var edits = new List<(string, ObservationChange)>();
        int reused = 0;
        var groups = Groups.ToBuilder();
        var totals = new Dictionary<string, (long Count, Int128 Sum)>(StringComparer.Ordinal);
        var affected = new SortedSet<string>(StringComparer.Ordinal);
        string? newId = null;
        if (route.Direction is null)
        {
            if (typeof(T) != typeof(TRoot)) throw new ArgumentException($"Expected {typeof(TRoot)}.");
            var keys = relation.ChangeKeys(before, after);
            affected.UnionWith(keys);
            if (before is not null && (!roots.TryGetValue(keys[0], out var prior)
                || !Equals(prior.Root, before)))
                throw new ArgumentException("Root before image does not match this snapshot.", nameof(before));
            if (after is not null)
            {
                newId = keys[^1];
                if ((before is null || keys[0] != newId) && roots.ContainsKey(newId))
                    throw new ArgumentException($"Duplicate root '{newId}'.", nameof(after));
            }
        }
        else
        {
            foreach (var image in new[] { inputEdit!.Before, inputEdit.After })
                if (image is not null && owners.TryGetValue(new(route.Input, image.Key), out var ids))
                    affected.UnionWith(ids);
        }

        foreach (var id in affected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var old = roots.GetValueOrDefault(id);
            var wasVisible = Documents.TryGetValue(id, out var previous);
            if (old is not null)
            {
                Accumulate(old, -1);
                RootedRelation<TResult>.ProjectionCache patched;
                ObservationChange delta;
                if (inputEdit is not null && (route.Direction == RelationshipTraversalDirection.Forward
                    ? relation.TryPatchParent(inputEdit, sources, old.Cache, out patched, out delta)
                    : relation.TryPatchChild(inputEdit, sources, old.Cache, limits, out patched, out delta)))
                {
                    var input = wasVisible ? previous : old.Predicate!.Input;
                    var value = ObservationValue.Changes.Apply(input, delta);
                    roots[id] = Select(old.Root, patched, old.Dependencies, old, value, delta, out var output);
                    reused += patched.Reused;
                    Publish(id, wasVisible, output, delta);
                    continue;
                }
                foreach (var lookup in old.Dependencies)
                {
                    var remaining = owners[lookup].Remove(id);
                    if (remaining.IsEmpty) owners.Remove(lookup);
                    else owners[lookup] = remaining;
                }
                roots.Remove(id);
            }

            var root = route.Direction is not null ? old!.Root : id == newId ? after as TRoot : null;
            if (root is null)
            {
                if (documents.Remove(id)) edits.Add((id, new ObservationChange.Remove()));
                continue;
            }

            // One root per page keeps correlation exact even for a filtered-out root or a DTO
            // that renames its identity. Missing targets must stay indexed for later inserts.
            var cache = new RootedRelation<TResult>.ProjectionCache();
            var page = await relation.ReadPageAsync(new[] { root }, sources, limits, null, cancellationToken,
                old?.Cache, cache, inputEdit)
                .ConfigureAwait(false);
            var dependencies = page.Dependencies.Select(d => new Lookup(d.Input, d.Key)).ToImmutableArray();
            foreach (var lookup in dependencies)
                owners[lookup] = owners.GetValueOrDefault(lookup, ImmutableHashSet<string>.Empty).Add(id);

            reused += cache.Reused;
            roots[id] = Evaluate(root, cache, dependencies, old, page.Rows.SingleOrDefault(),
                wasVisible ? previous : null, out var visible, out var edit);
            Publish(id, wasVisible, visible, edit);
        }

        void Publish(string id, bool wasVisible, ObservationValue? visible, ObservationChange edit)
        {
            documents.Remove(id);
            if (visible is { } document)
            {
                documents[id] = document;
                edits.Add((id, wasVisible ? edit : new ObservationChange.Replace(document)));
            }
            else if (wasVisible) edits.Add((id, new ObservationChange.Remove()));
            Accumulate(roots[id], 1);
        }

        foreach (var (key, total) in totals)
        {
            if (total.Count == 0) groups.Remove(key);
            else groups[key] = Contribution is null
                ? ObservationValue.FromObject(new { total.Count })
                : ObservationValue.FromObject(new { total.Count, Sum = checked((long)total.Sum) });
        }
        cancellationToken.ThrowIfCancellationRequested();
        var next = new Snapshot(roots.ToImmutable(), owners.ToImmutable(), documents.ToImmutable(), groups.ToImmutable());
        return new(new(this, next), ObservationChange.Edit([.. edits]),
            Changes(totals.Keys, Groups, next.Groups), [.. affected]) { ReusedChildProjections = reused };

        // Widen before retracting. Intermediate totals can exceed Int64 even when both snapshots fit.
        void Accumulate(Entry entry, int sign)
        {
            if (entry.Key is null) return;
            var key = entry.Key.Value.GetRequiredString();
            if (!totals.TryGetValue(key, out var total) && Groups.TryGetValue(key, out var prior))
                total = (prior.Fields!["Count"].GetInt64(), Contribution is null ? 0 : prior.Fields["Sum"].GetInt64());
            totals[key] = (total.Count + sign, total.Sum + sign * (Int128)(entry.Amount?.Value.GetInt64() ?? 0));
        }
    }

    Entry Evaluate(TRoot root, RootedRelation<TResult>.ProjectionCache cache,
        ImmutableArray<Lookup> dependencies, Entry? old, TResult? row, ObservationValue? priorDocument,
        out ObservationValue? visible, out ObservationChange documentEdit)
    {
        visible = null;
        documentEdit = ObservationValue.Changes.Identity;
        if (row is null) return new(root, cache, dependencies, null, null, null);

        // Every active expression was initialized on the same document. Compute its edit once.
        var value = ObservationValue.FromClrPropertyBag(row);
        var previous = priorDocument ?? old?.Predicate?.Input;
        if (previous is { } input)
        {
            documentEdit = ObservationValue.StructuralChanges.Diff(input, value, identities);
            // Retain the previous children for unaffected identities, including after reordering.
            value = ObservationValue.Changes.Apply(input, documentEdit);
        }
        return Select(root, cache, dependencies, old, value, documentEdit, out visible);
    }

    Entry Select(TRoot root, RootedRelation<TResult>.ProjectionCache cache,
        ImmutableArray<Lookup> dependencies, Entry? old, ObservationValue value,
        ObservationChange edit, out ObservationValue? visible)
    {
        visible = null;
        DifferentialState? Advance(ExprDifferential? plan, DifferentialState? state) =>
            state is null ? plan?.Initialize(value) : state.ApplyValidated(edit, value).State;

        var predicate = Advance(Predicate, old?.Predicate);
        if (predicate is not null && !predicate.Value.GetBoolean())
            return new(root, cache, dependencies, predicate, null, null);

        visible = value;
        return new(root, cache, dependencies, predicate, Advance(GroupKey, old?.Key), Advance(Contribution, old?.Amount));
    }

    static ObservationChange Changes(IEnumerable<string> touched,
        ImmutableDictionary<string, ObservationValue> before, ImmutableDictionary<string, ObservationValue> after)
    {
        ObservationChange Change(string id)
        {
            if (!after.TryGetValue(id, out var value))
                return before.ContainsKey(id) ? new ObservationChange.Remove() : ObservationValue.Changes.Identity;
            return before.TryGetValue(id, out var previous)
                ? ObservationValue.Changes.Diff(previous, value)
                : new ObservationChange.Replace(value);
        }
        return ObservationChange.Edit([.. touched.Select(id => (id, Change(id)))]);
    }
}
