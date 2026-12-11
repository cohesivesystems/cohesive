using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Cohesive.Relations.Execution;

// Populated during binding, then shared read-only between direct mapping and deferred evaluation.
// The flat sequence preserves source order. Links let the mapper visit one owner's children in that order.
internal sealed class OwnerScopedChildIndex(int capacity)
{
    const int LinearSearchLimit = 8;
    readonly List<Entry> entries = new(capacity);
    readonly Dictionary<string, Group> groups = new(StringComparer.Ordinal);

    struct Entry(string owner, string id, ObservationValue value)
    {
        internal readonly string Owner = owner;
        internal readonly string Id = id;
        internal readonly ObservationValue Value = value;
        internal int Next = -1;
    }

    struct Group
    {
        internal int First;
        internal int Last;
        internal int Count;
        internal HashSet<string>? Identities;
    }

    internal int Count => entries.Count;

    internal bool TryAdd(string owner, string id, ObservationValue value)
    {
        ref var group = ref CollectionsMarshal.GetValueRefOrAddDefault(groups, owner, out var exists);
        if (exists)
        {
            var prior = CollectionsMarshal.AsSpan(entries);
            if (!AddIdentity(ref group, prior, id)) return false;
            prior[group.Last].Next = entries.Count;
        }
        else
        {
            group.First = entries.Count;
        }

        group.Last = entries.Count;
        group.Count++;
        entries.Add(new(owner, id, value));
        return true;
    }

    static bool AddIdentity(ref Group group, ReadOnlySpan<Entry> entries, string id)
    {
        if (group.Identities is { } ids) return ids.Add(id);
        // Most groups are small. Promote once, keeping insertion linear overall for large groups.
        if (group.Count == LinearSearchLimit)
        {
            group.Identities = new(StringComparer.Ordinal);
            for (var i = group.First; i >= 0; i = entries[i].Next)
                group.Identities.Add(entries[i].Id);
            return group.Identities.Add(id);
        }

        for (var i = group.First; i >= 0; i = entries[i].Next)
            if (entries[i].Id == id) return false;
        return true;
    }

    internal bool TryGetGroup(string owner, out int first, out int count)
    {
        var found = groups.TryGetValue(owner, out var group);
        first = group.First;
        count = group.Count;
        return found;
    }

    internal ObservationValue ReadNext(ref int position)
    {
        var entry = entries[position];
        position = entry.Next;
        return entry.Value;
    }

    // Length-prefix the owner to preserve canonical identities even when either component contains separators.
    internal static string EvidenceIdentity(string owner, string id) =>
        string.Create(CultureInfo.InvariantCulture, $"{owner.Length}:{owner}{id}");

    internal ImmutableArray<(string Id, ObservationValue Value)> EvidenceRows()
    {
        var rows = ImmutableArray.CreateBuilder<(string, ObservationValue)>(entries.Count);
        foreach (var entry in entries)
            rows.Add((EvidenceIdentity(entry.Owner, entry.Id), entry.Value));
        return rows.MoveToImmutable();
    }
}
