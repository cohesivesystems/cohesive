namespace Cohesive.Relations.Execution;

/// <summary>Ordered winners and counts of distinct keys lost by each owner.</summary>
public interface IRankedKeys<TOwner, TKey> where TOwner : notnull where TKey : notnull
{
    /// <summary>One winner per key in key order.</summary>
    IReadOnlyList<(TKey Key, TOwner Owner)> Winners();

    /// <summary>Positive counts only, in owner order.</summary>
    IReadOnlyList<(TOwner Owner, int Count)> LossCounts();
}

/// <summary>
/// Rekey each owner replacement by its distinct keys. Lowest rank wins, then lowest owner.
/// Supply immutable keys and total orders consistent with equality. Strings default to ordinal.
/// Serialize access. Only keys in the old and new replacements are visited during a change.
/// </summary>
public sealed class RankedKeys<TOwner, TKey> : IRankedKeys<TOwner, TKey>
    where TOwner : notnull where TKey : notnull
{
    internal sealed record Contribution(long Rank, HashSet<TKey> Keys);
    readonly RelationLifetime lifetime;
    readonly Dictionary<TOwner, Contribution> owners = [];
    readonly Dictionary<TKey, SortedSet<(long Rank, TOwner Owner)>> candidates = [];
    readonly Dictionary<TKey, TOwner> winners = [];
    readonly Dictionary<TOwner, int> losses = [];
    readonly IComparer<TOwner> ownerOrder;
    readonly IComparer<TKey> keyOrder;
    readonly IComparer<(long Rank, TOwner Owner)> priority;

    /// <summary>Use rankOrder to change priority without negating signed ranks.</summary>
    public RankedKeys(IComparer<TOwner>? ownerOrder = null, IComparer<TKey>? keyOrder = null,
        IComparer<long>? rankOrder = null) : this(new RelationLifetime(), ownerOrder, keyOrder, rankOrder) { }

    internal RankedKeys(RelationLifetime lifetime, IComparer<TOwner>? ownerOrder,
        IComparer<TKey>? keyOrder, IComparer<long>? rankOrder)
    {
        this.lifetime = lifetime;
        this.ownerOrder = ownerOrder ?? DefaultOrder<TOwner>();
        this.keyOrder = keyOrder ?? DefaultOrder<TKey>();
        rankOrder ??= Comparer<long>.Default;
        priority = Comparer<(long Rank, TOwner Owner)>.Create((a, b) =>
        {
            int rank = rankOrder.Compare(a.Rank, b.Rank);
            return rank != 0 ? rank : this.ownerOrder.Compare(a.Owner, b.Owner);
        });
    }

    internal static IComparer<T> DefaultOrder<T>() => typeof(T) == typeof(string)
        ? (IComparer<T>)(object)StringComparer.Ordinal : Comparer<T>.Default;

    /// <summary>Capture a complete replacement. Empty input retracts this owner.</summary>
    public void Replace(TOwner owner, long rank, IEnumerable<TKey> keys)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(keys);
        using var edit = lifetime.Edit();
        Commit(owner, Capture(rank, keys));
    }

    /// <summary>Remove every claim for this owner, promoting other owners as needed.</summary>
    public void Remove(TOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        using var edit = lifetime.Edit();
        Commit(owner, null);
    }

    internal static Contribution? Capture(long rank, IEnumerable<TKey> keys)
    {
        HashSet<TKey> distinct = [];
        foreach (var key in keys)
        {
            ArgumentNullException.ThrowIfNull(key);
            distinct.Add(key);
        }
        return distinct.Count == 0 ? null : new(rank, distinct);
    }

    internal void Commit(TOwner owner, Contribution? next)
    {
        try
        {
            if (owners.Remove(owner, out var old))
                foreach (var key in old.Keys)
                    Change(key, owner, old.Rank, false);
            if (next is null) return;
            owners.Add(owner, next);
            foreach (var key in next.Keys)
                Change(key, owner, next.Rank, true);
        }
        catch
        {
            lifetime.Failed = true;
            throw;
        }
    }

    void Change(TKey key, TOwner owner, long rank, bool add)
    {
        if (!candidates.TryGetValue(key, out var queue))
            candidates.Add(key, queue = new(priority));
        // Losses are memberships minus wins. Reverse the old winner's credit first.
        if (winners.Remove(key, out var prior)) Adjust(prior, 1);
        if (!(add ? queue.Add((rank, owner)) : queue.Remove((rank, owner))))
            throw new InvalidOperationException("Ranking must distinguish different owners.");
        Adjust(owner, add ? 1 : -1);
        if (queue.Count == 0)
        {
            candidates.Remove(key);
            return;
        }
        var winner = queue.Min.Owner;
        winners.Add(key, winner);
        Adjust(winner, -1);
    }

    void Adjust(TOwner owner, int delta)
    {
        int count = checked(losses.GetValueOrDefault(owner) + delta);
        if (count == 0) losses.Remove(owner);
        else losses[owner] = count;
    }

    /// <inheritdoc/>
    public IReadOnlyList<(TKey Key, TOwner Owner)> Winners()
    {
        using var read = lifetime.Read();
        return winners.OrderBy(p => p.Key, keyOrder).Select(p => (p.Key, p.Value)).ToArray();
    }

    /// <inheritdoc/>
    public IReadOnlyList<(TOwner Owner, int Count)> LossCounts()
    {
        using var read = lifetime.Read();
        return losses.OrderBy(p => p.Key, ownerOrder).Select(p => (p.Key, p.Value)).ToArray();
    }
}
