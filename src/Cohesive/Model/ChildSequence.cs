using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Cohesive.Model;

/// <summary>Immutable child snapshots. Large edits share untouched blocks, while
/// callers requesting contiguous storage share one published array per snapshot.</summary>
internal sealed class ChildSequence<T>
{
    const int Capacity = 32;
    readonly record struct Block(int Start, T[] Items);
    readonly Block[]? blocks;
    readonly int count;
    ImmutableArray<T> flat;

    internal ChildSequence(ImmutableArray<T> values) => flat = values;
    ChildSequence(Block[] blocks, int count) => (this.blocks, this.count) = (blocks, count);

    internal int Length => blocks is null ? flat.Length : blocks[count - 1].Start + blocks[count - 1].Items.Length;

    // First block whose exclusive end lies beyond this position.
    int Locate(int index)
    {
        int lo = 0, hi = count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            var block = blocks![mid];
            if (index < block.Start + block.Items.Length) hi = mid;
            else lo = mid + 1;
        }
        return lo;
    }

    internal T this[int index]
    {
        get
        {
            if (blocks is null) return flat[index];
            var block = blocks[Locate(index)];
            return block.Items[index - block.Start];
        }
    }

    internal ImmutableArray<T> Array
    {
        get
        {
            if (flat.IsDefault)
            {
                var items = new T[Length];
                foreach (var block in blocks.AsSpan(0, count))
                    block.Items.CopyTo(items, block.Start);
                ImmutableInterlocked.InterlockedInitialize(ref flat, ImmutableCollectionsMarshal.AsImmutableArray(items));
            }
            return flat;
        }
    }

    internal int Search(T item, IComparer<T> comparer)
    {
        if (blocks is null) return flat.BinarySearch(item, comparer);
        int lo = 0, hi = count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (comparer.Compare(blocks[mid].Items[^1], item) < 0) lo = mid + 1;
            else hi = mid;
        }
        var block = blocks[lo];
        int result = System.Array.BinarySearch(block.Items, item, comparer);
        return result < 0 ? result - block.Start : result + block.Start;
    }

    internal ChildSequence<T> Splice(int? from, int? to, T value)
    {
        // Leave small sequences flat. Demote with hysteresis to avoid oscillation.
        if (Length < (blocks is null ? 2 * Capacity : Capacity))
        {
            var values = Array;
            if (from is null) return new(values.Insert(to!.Value, value));
            if (to is null) return new(values.RemoveAt(from.Value));
            if (from == to) return new(values.SetItem(from.Value, value));
            var copy = values.ToBuilder();
            copy.RemoveAt(from.Value);
            copy.Insert(to.Value, value);
            return new(copy.MoveToImmutable());
        }

        // Two cuts and the inserted item add at most three blocks. The directory
        // belongs to this snapshot. Never retain a slice of the original flat array.
        var next = new Block[(blocks is null ? (Length - 1) / Capacity + 1 : count) + 3];
        int used = 0, written = 0;
        void Append(ReadOnlySpan<T> span, T[]? whole = null)
        {
            if (used > 0 && next[used - 1].Items.Length + span.Length <= Capacity)
            {
                var last = next[used - 1];
                next[used - 1] = new(last.Start, [.. last.Items, .. span]);
            }
            else
                next[used++] = new(written, whole ?? span.ToArray());
            written += span.Length;
        }

        void Range(int start, int end)
        {
            if (start >= end) return;
            if (blocks is null)
            {
                while (start < end)
                {
                    int take = Math.Min(Capacity, end - start);
                    Append(flat.AsSpan(start, take));
                    start += take;
                }
                return;
            }
            int i = Locate(start);
            while (start < end)
            {
                var block = blocks[i++];
                int offset = start - block.Start;
                int length = Math.Min(end - start, block.Items.Length - offset);
                Append(block.Items.AsSpan(offset, length), length == block.Items.Length ? block.Items : null);
                start += length;
            }
        }

        // Translate the destination in the final sequence into a gap in the original.
        int remove = from ?? Length;
        int insert = to is int destination ? destination + (remove < destination ? 1 : 0) : Length;
        Range(0, Math.Min(remove, insert));
        if (remove < insert) Range(remove + 1, insert);
        if (to.HasValue) Append([value]);
        if (insert < remove) Range(insert, remove);
        Range(Math.Max(insert, remove + 1), Length);
        return new(next, used);
    }
}
