using System.Collections.Immutable;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Execution;

/// <summary>Shared terminal assembly for native and composed complete row results.</summary>
public static class NestedQueryResultAssembler
{
    /// <summary>Assembles one parent using the portable result contract.</summary>
    /// <param name="definition">Canonical field, identity, absence and ordering policy.</param>
    /// <param name="rows">Complete rows from the declared result, after execution has established completeness.</param>
    /// <param name="cancellationToken">Cancels assembly between rows.</param>
    /// <returns>Null observation for no parent, otherwise the nested object.</returns>
    /// <exception cref="ArgumentNullException">Definition is null.</exception>
    /// <exception cref="ArgumentException">The assembly contract is empty or ambiguous.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="InvalidOperationException">Rows violate identity, required-field or consistency guarantees.</exception>
    public static ObservationValue Assemble(NestedQueryResultAssembly definition, ImmutableArray<ObservationValue> rows, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        definition.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (rows.IsDefaultOrEmpty) return ObservationValue.Null;
        return AssembleValidated(definition, rows, cancellationToken);
    }

    static ObservationValue AssembleValidated(NestedQueryResultAssembly definition,
        ImmutableArray<ObservationValue> rows, CancellationToken cancellationToken)
    {
        var parentId = Key(rows[0], definition.Identity, required: true)!;
        var parent = Project(rows[0], definition.Fields, definition.Collections.Length);
        var children = definition.Collections.Select(_ => new ChildCollection()).ToArray();
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Key(row, definition.Identity, required: true) != parentId || !Matches(row, definition.Fields, parent))
                throw new InvalidOperationException("Nested result contains multiple parents or conflicting parent fields.");
            for (var index = 0; index < definition.Collections.Length; index++)
                AddChild(definition.Collections[index], row, children[index]);
        }
        return Finish(definition, parent, children);
    }

    static void AddChild(QueryResultCollectionAssembly collection, ObservationValue row,
        ChildCollection children)
    {
        var key = Key(row, collection.Identity, required: false);
        if (key is null) return;
        children.Add(key, ObservationValue.FromOwnedObject(Project(row, collection.Fields)));
    }

    // Each page owns its scratch buffers. Only the final immutable array escapes.
    internal sealed class ChildCollection
    {
        readonly Dictionary<string, ObservationValue> values = new(StringComparer.Ordinal);
        readonly List<(string Key, long Rank)> order = [];

        internal void Add(string key, ObservationValue child)
        {
            if (!values.TryAdd(key, child) && !values[key].Equals(child))
                throw new InvalidOperationException("Nested result contains conflicting fields for a repeated child identity.");
        }

        // Identity breaks ties even when the child DTO omits the key.
        internal static int Compare((string Key, long Rank) a, (string Key, long Rank) b) =>
            a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : StringComparer.Ordinal.Compare(a.Key, b.Key);

        internal ObservationValue Finish(QueryResultCollectionAssembly collection,
            ChildSequence<(string Key, long Rank)>? prior = null,
            List<ChildSequence<(string Key, long Rank)>>? capture = null)
        {
            if (values.Count == 0)
            {
                capture?.Add(new([]));
                return ObservationValue.FromImmutableArray([]);
            }
            var field = values.Count > 1 || capture is not null ? collection.OrderBy?.Segments[0].Segment : null;
            long Rank(ObservationValue value) => field is null ? 0 : value.GetProperty(field).GetInt64();
            if (prior is null || prior.Length == 0)
            {
                foreach (var (key, value) in values) order.Add((key, Rank(value)));
                order.Sort(Compare);
            }
            else
            {
                // Retain the sorted subsequence. Only additions and rank changes need sorting.
                var pending = new HashSet<string>(values.Keys, StringComparer.Ordinal);
                foreach (var item in prior.Array)
                    if (values.TryGetValue(item.Key, out var value) && Rank(value) == item.Rank)
                    {
                        order.Add(item);
                        pending.Remove(item.Key);
                    }
                if (pending.Count != 0)
                {
                    var added = pending.Select(key => (Key: key, Rank: Rank(values[key]))).ToArray();
                    Array.Sort(added, Compare);
                    var i = order.Count - 1;
                    var j = added.Length - 1;
                    order.AddRange(added);
                    for (int k = order.Count - 1; j >= 0; k--)
                        order[k] = i >= 0 && Compare(order[i], added[j]) > 0 ? order[i--] : added[j--];
                }
            }
            capture?.Add(new([.. order]));
            var items = ImmutableArray.CreateBuilder<ObservationValue>(order.Count);
            foreach (var item in order)
                items.Add(values[item.Key]);
            order.Clear();
            values.Clear();
            return ObservationValue.FromImmutableArray(items.MoveToImmutable());
        }
    }

    internal static ObservationValue Finish(NestedQueryResultAssembly definition, Dictionary<string, ObservationValue> parent,
        ChildCollection[] children)
    {
        for (var index = 0; index < definition.Collections.Length; index++)
        {
            var collection = definition.Collections[index];
            parent.Add(collection.Target.Segments[0].Segment!, children[index].Finish(collection));
        }
        return ObservationValue.FromOwnedObject(parent);
    }

    /// <summary>Assembles complete rooted relation rows independently, preserving input provenance and root identity.</summary>
    /// <param name="definition">Canonical nested-result mappings on the relation.</param>
    /// <param name="rows">Complete raw rows with retained root occurrences.</param>
    /// <param name="cancellationToken">Cancellation between roots and rows.</param>
    /// <returns>One nested object for each represented root; absent roots produce no object.</returns>
    /// <exception cref="ArgumentNullException">The assembly is null.</exception>
    /// <exception cref="ArgumentException">The assembly contract or contributing occurrence identities are inconsistent.</exception>
    /// <exception cref="InvalidOperationException">Rows are incomplete, unrooted, or contain inconsistent parent/child data.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static ImmutableArray<RelationQueryOutputRow> AssembleRoots(NestedQueryResultAssembly definition,
        ImmutableArray<RelationQueryOutputRow> rows, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        definition.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (rows.IsDefaultOrEmpty) return [];
        if (rows.Any(row => !row.IsComplete || row.Root?.ObservationIdentity is null))
            throw new InvalidOperationException("Nested relation assembly requires complete rooted rows.");
        var result = ImmutableArray.CreateBuilder<RelationQueryOutputRow>();
        foreach (var group in rows.GroupBy(row => (row.Root!.Binding, row.Root.ObservationIdentity))
                     .OrderBy(group => group.Key.Binding.Value, StringComparer.Ordinal)
                     .ThenBy(group => group.Key.ObservationIdentity, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = group.First();
            if (Key(first.Value, definition.Identity, required: true) != group.Key.ObservationIdentity)
                throw new InvalidOperationException("Nested relation identity must match its root observation identity.");
            var value = AssembleValidated(definition, [.. group.Select(row => row.Value)], cancellationToken);
            var occurrences = group.SelectMany(row => row.InputOccurrences).ToImmutableArray();
            result.Add(new(definition.Shape, value, ObservationValue.FromString(group.Key.ObservationIdentity!),
                first.Root, occurrences, []));
        }
        return result.ToImmutable();
    }

    static string? Key(ObservationValue row, FieldPath path, bool required)
    {
        var key = row.TryGetField(path, out var value) ? IdentityKey(value) : null;
        if (required && key is null) throw new InvalidOperationException("Nested result requires a parent identity.");
        return key;
    }

    internal static string? IdentityKey(ObservationValue value)
    {
        if (value.Kind is ObservationValueKind.Null or ObservationValueKind.Undefined) return null;
        if (value.Kind != ObservationValueKind.String || string.IsNullOrWhiteSpace(value.String)) throw new InvalidOperationException("Nested result identities must be nonempty ordinal strings.");
        return value.String;
    }

    static bool Matches(ObservationValue row, ImmutableArray<QueryResultFieldMapping> fields, Dictionary<string, ObservationValue> projected)
    {
        foreach (var field in fields)
            if (!row.TryGetField(field.Source, out var actual)
                || !projected.TryGetValue(field.Target.Segments[0].Segment!, out var expected) || !actual.Equals(expected))
                return false;
        return true;
    }

    static Dictionary<string, ObservationValue> Project(ObservationValue row,
        ImmutableArray<QueryResultFieldMapping> fields, int collections = 0)
    {
        var values = new Dictionary<string, ObservationValue>(fields.Length + collections, StringComparer.Ordinal);
        foreach (var field in fields)
        {
            AddField(values, field.Target.Segments[0].Segment!,
                row.TryGetField(field.Source, out var value) ? value : default);
        }
        return values;
    }

    internal static void AddField(Dictionary<string, ObservationValue> values, string name, ObservationValue value)
    {
        values.Add(name, RequireField(value));
    }

    internal static ObservationValue RequireField(ObservationValue value) =>
        value.Kind == ObservationValueKind.Undefined
            ? throw new InvalidOperationException("Nested result is missing a declared field.")
            : value;
}
