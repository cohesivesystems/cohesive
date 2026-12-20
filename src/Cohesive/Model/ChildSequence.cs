using System.Collections.Immutable;

namespace Cohesive.Model;

/// <summary>Immutable child snapshots. Promote on the first large edit and copy only
/// the affected tree paths thereafter. Contiguous readers share one materialization.</summary>
internal sealed class ChildSequence<T>
{
    readonly ImmutableList<T>? tree;
    ImmutableArray<T> flat;

    internal ChildSequence(ImmutableArray<T> values) => flat = values;
    ChildSequence(ImmutableList<T> values) => tree = values;

    internal int Length => tree?.Count ?? flat.Length;
    internal T this[int index] => tree is null ? flat[index] : tree[index];

    internal ImmutableArray<T> Array
    {
        get
        {
            if (flat.IsDefault)
                ImmutableInterlocked.InterlockedInitialize(ref flat, tree!.ToImmutableArray());
            return flat;
        }
    }

    internal int Search(T item, IComparer<T> comparer) =>
        tree?.BinarySearch(item, comparer) ?? flat.BinarySearch(item, comparer);

    internal ChildSequence<T> Splice(int? from, int? to, T value)
    {
        // Small arrays are cheaper to copy. Keep a promoted tree even if it shrinks
        // so alternating inserts and removals cannot repeatedly rebuild the tree.
        if (tree is null && flat.Length < 64)
        {
            if (from is null) return new(flat.Insert(to!.Value, value));
            if (to is null) return new(flat.RemoveAt(from.Value));
            if (from == to) return new(flat.SetItem(from.Value, value));
            var copy = flat.ToBuilder();
            copy.RemoveAt(from.Value);
            copy.Insert(to.Value, value);
            return new(copy.MoveToImmutable());
        }

        var items = tree ?? flat.ToImmutableList();
        if (from == to) return new(items.SetItem(from!.Value, value));
        if (from.HasValue) items = items.RemoveAt(from.Value);
        if (to.HasValue) items = items.Insert(to.Value, value);
        return new(items);
    }
}
