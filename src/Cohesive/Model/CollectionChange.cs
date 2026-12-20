using System.Collections.Immutable;

namespace Cohesive.Model;

public abstract partial record ObservationChange
{
    /// <summary>One child in a keyed array. Positions refer to the original and final arrays respectively.</summary>
    /// <param name="Key">Ordinal child identity.</param>
    /// <param name="From">Original position, absent for insertion.</param>
    /// <param name="To">Final position, absent for removal.</param>
    /// <param name="Change">Field edit, inserted value, removal or identity for a pure move.</param>
    public sealed record Child(string Key, int? From, int? To, ObservationChange Change);

    /// <summary>Simultaneous keyed edits. Children without edits retain their relative order.</summary>
    public sealed record Collection : ObservationChange
    {
        internal Collection(string identity, int length, ImmutableArray<Child> edits)
            => (Identity, OriginalLength, Edits) = (identity, length, edits);

        /// <summary>Literal identity field on each projected child.</summary>
        public string Identity { get; }
        /// <summary>Required base array length.</summary>
        public int OriginalLength { get; }
        /// <summary>Only inserted, deleted, changed or explicitly repositioned children.</summary>
        public ImmutableArray<Child> Edits { get; }

        // Copy contiguous ranges into the new immutable snapshot. No sibling values are inspected.
        internal static ImmutableArray<T> Splice<T>(ImmutableArray<T> rows, int? from, int? to, T value)
        {
            if (from is null) return rows.Insert(to!.Value, value);
            if (to is null) return rows.RemoveAt(from.Value);
            if (from == to) return rows.SetItem(from.Value, value);

            var copy = rows.ToArray();
            if (from < to)
                Array.Copy(copy, from.Value + 1, copy, from.Value, to.Value - from.Value);
            else
                Array.Copy(copy, to.Value, copy, to.Value + 1, from.Value - to.Value);
            copy[to.Value] = value;
            return System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(copy);
        }

        internal ObservationValue Apply(ObservationValue before)
        {
            if (before.Kind != ObservationValueKind.Array || before.Array.Length != OriginalLength)
                throw new ArgumentException("Collection edit requires its original array length.", nameof(before));
            var rows = before.Array;
            if (Edits is [var single])
            {
                var prior = single.From is int index ? rows[index] : ObservationValue.Undefined;
                if (single.From.HasValue && ChildKey(prior, Identity) != single.Key)
                    throw new ArgumentException("Collection edit does not match the original child.", nameof(before));
                var value = single.To.HasValue ? ObservationValue.Changes.Apply(prior, single.Change) : default;
                return ObservationValue.FromImmutableArray(Splice(rows, single.From, single.To, value));
            }
            var length = OriginalLength;
            foreach (var edit in Edits)
                length += edit.From is null ? 1 : edit.To is null ? -1 : 0;

            var result = ImmutableArray.CreateBuilder<ObservationValue>(length);
            result.Count = length;
            var removed = new bool[OriginalLength];
            foreach (var edit in Edits)
            {
                var prior = ObservationValue.Undefined;
                if (edit.From is int from)
                {
                    prior = rows[from];
                    if (ChildKey(prior, Identity) != edit.Key)
                        throw new ArgumentException("Collection edit does not match the original child.", nameof(before));
                    removed[from] = true;
                }
                if (edit.To is int to)
                    result[to] = ObservationValue.Changes.Apply(prior, edit.Change);
            }

            // Fill holes with the untouched observations, preserving their backing fields.
            for (int i = 0, j = 0; i < rows.Length; i++)
            {
                if (removed[i]) continue;
                while (result[j].Kind != ObservationValueKind.Undefined) j++;
                result[j++] = rows[i];
            }
            return ObservationValue.FromImmutableArray(result.MoveToImmutable());
        }
    }

    /// <summary>Compare arrays of records by a declared identity, preserving structural edits within children.</summary>
    /// <param name="before">Original ordered children.</param>
    /// <param name="after">Desired ordered children.</param>
    /// <param name="identity">Literal name of a unique, nonempty string field.</param>
    /// <returns>A simultaneous collection edit or the identity.</returns>
    /// <exception cref="ArgumentException">Either input is not an array or lacks valid distinct keys.</exception>
    public static ObservationChange DiffCollection(ObservationValue before, ObservationValue after, string identity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        if (before.Kind != ObservationValueKind.Array || after.Kind != ObservationValueKind.Array)
            throw new ArgumentException("Keyed changes require two arrays.");
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        var edits = ImmutableArray.CreateBuilder<Child>();
        for (int i = 0; i < before.Array.Length; i++)
            positions.Add(ChildKey(before.Array[i], identity), i);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lastKept = -1;
        for (int i = 0; i < after.Array.Length; i++)
        {
            var row = after.Array[i];
            var key = ChildKey(row, identity);
            if (!seen.Add(key)) throw new ArgumentException($"Duplicate child '{key}'.", nameof(after));
            if (!positions.Remove(key, out var from))
            {
                edits.Add(new(key, null, i, new Replace(row)));
                continue;
            }
            var change = ObservationValue.Changes.Diff(before.Array[from], row);
            // Only unchanged rows in increasing source order can flow implicitly into the gaps.
            if (change is Unchanged && from > lastKept) lastKept = from;
            else edits.Add(new(key, from, i, change));
        }
        foreach (var (key, from) in positions)
            edits.Add(new(key, from, null, new Remove()));
        return edits.Count == 0 ? ObservationValue.Changes.Identity
            : new Collection(identity, before.Array.Length, edits.DrainToImmutable());
    }

    static string ChildKey(ObservationValue row, string identity) =>
        row.TryGetProperty(identity, out var key) && key.Kind == ObservationValueKind.String
            && !string.IsNullOrWhiteSpace(key.String) ? key.String
            : throw new ArgumentException($"Expected a string child identity in '{identity}'.");
}
