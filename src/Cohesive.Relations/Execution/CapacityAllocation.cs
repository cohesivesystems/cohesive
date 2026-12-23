namespace Cohesive.Relations.Execution;

/// <summary>Independent settings and ordered snapshots for a capacity allocation.</summary>
public interface ICapacityAllocation<TOwner, TKey> where TOwner : notnull where TKey : notnull
{
    /// <summary>Replace the nonnegative capacity of a key. Defaults to one.</summary>
    void SetCapacity(TKey key, int slots);
    /// <summary>Replace signed priority and nonnegative demand ceiling. Defaults to zero and unlimited.</summary>
    void SetDemand(TOwner owner, int priority, int maximumUnits);
    /// <summary>Replace both choice and acceptance rules for an owner. The policy survives removal.</summary>
    void SetPolicy(TOwner owner, AllocationPolicy<TKey> policy);
    /// <summary>One row per award in key then owner order.</summary>
    IReadOnlyList<(TKey Key, TOwner Owner)> Awards();
    /// <summary>Positive unmet demand in owner order.</summary>
    IReadOnlyList<(TOwner Owner, int Missing)> Shortages();
}

/// <summary>Greedy allocation of distinct keys by descending priority, ascending rank and owner.
/// By default owners take available keys in ascending order, at most once per key. Settings survive removal.
/// Use immutable, comparable IDs with ordering consistent with equality. Strings use ordinal order.
/// Serialize access and rebuild after publication failure.</summary>
public sealed class CapacityAllocation<TOwner, TKey> : ICapacityAllocation<TOwner, TKey>
    where TOwner : notnull where TKey : notnull
{
    readonly RelationLifetime lifetime;
    readonly Dictionary<TOwner, (long Rank, TKey[] Keys)> claims = [];
    readonly Dictionary<TKey, HashSet<TOwner>> competitors = [];
    readonly Dictionary<TOwner, (int Priority, int Limit)> demand = [];
    readonly Dictionary<TOwner, AllocationPolicy<TKey>> policies = [];
    readonly Dictionary<TKey, int> capacity = [];
    readonly Dictionary<TOwner, List<TKey>> awarded = [];
    readonly Dictionary<TOwner, int> missing = [];
    static readonly IComparer<TOwner> Owners = RankedKeys<TOwner, TKey>.DefaultOrder<TOwner>();
    static readonly IComparer<TKey> Keys = RankedKeys<TOwner, TKey>.DefaultOrder<TKey>();

    /// <summary>Create an empty standalone allocation.</summary>
    public CapacityAllocation() : this(new RelationLifetime()) { }

    internal CapacityAllocation(RelationLifetime lifetime) => this.lifetime = lifetime;

    /// <summary>Replace all choices for an owner. Lower ranks win within a priority.</summary>
    public void Replace(TOwner owner, long rank, IEnumerable<TKey> keys)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(keys);
        using var edit = lifetime.Edit();
        Commit(owner, RankedKeys<TOwner, TKey>.Capture(rank, keys));
    }

    /// <summary>Withdraw an owner's choices, retaining its settings.</summary>
    public void Remove(TOwner owner) => Replace(owner, 0, Array.Empty<TKey>());

    /// <inheritdoc/>
    public void SetCapacity(TKey key, int slots)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfNegative(slots);
        using var edit = lifetime.Read();
        if (capacity.GetValueOrDefault(key, 1) == slots) return;
        if (slots == 1) capacity.Remove(key);
        else capacity[key] = slots;
        if (competitors.TryGetValue(key, out var peers)) Rebalance(peers);
    }

    /// <inheritdoc/>
    public void SetDemand(TOwner owner, int priority, int maximumUnits)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumUnits);
        using var edit = lifetime.Read();
        if (priority == 0 && maximumUnits == int.MaxValue) demand.Remove(owner);
        else demand[owner] = (priority, maximumUnits);
        if (claims.ContainsKey(owner)) Rebalance([owner]);
    }

    /// <inheritdoc/>
    public void SetPolicy(TOwner owner, AllocationPolicy<TKey> policy)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(policy);
        using var edit = lifetime.Read();
        // Preferences change the traversal order, never membership or the reverse index.
        bool active = claims.TryGetValue(owner, out var claim);
        if (active) claims[owner] = (claim.Rank, policy.Order(claim.Keys, Keys));
        if (policy == AllocationPolicy<TKey>.Default) policies.Remove(owner);
        else policies[owner] = policy;
        if (active) Rebalance([owner]);
    }

    AllocationPolicy<TKey> Policy(TOwner owner) =>
        policies.GetValueOrDefault(owner, AllocationPolicy<TKey>.Default);

    internal void Commit(TOwner owner, RankedKeys<TOwner, TKey>.Contribution? next)
    {
        var keys = next == null ? null : Policy(owner).Order(next.Keys, Keys);
        HashSet<TOwner> seeds = [owner];
        // Removing a bridge can split the graph. Seed every former neighbor as well.
        if (claims.Remove(owner, out var old))
            foreach (var key in old.Keys)
            {
                var peers = competitors[key];
                peers.Remove(owner);
                if (peers.Count == 0) competitors.Remove(key);
                else seeds.UnionWith(peers);
            }
        if (next != null && keys != null)
        {
            claims.Add(owner, (next.Rank, keys));
            foreach (var key in keys)
            {
                if (!competitors.TryGetValue(key, out var peers)) competitors.Add(key, peers = []);
                peers.Add(owner);
            }
        }
        Rebalance(seeds);
    }

    void Rebalance(IEnumerable<TOwner> seeds)
    {
        try
        {
            // Even a full or disabled alternative connects potentially competing owners.
            var affected = new HashSet<TOwner>(seeds);
            var queue = new Queue<TOwner>(affected);
            HashSet<TKey> visited = [];
            while (queue.TryDequeue(out var owner))
            {
                awarded.Remove(owner);
                missing.Remove(owner);
                if (!claims.TryGetValue(owner, out var claim)) continue;
                foreach (var key in claim.Keys)
                    if (visited.Add(key))
                        foreach (var peer in competitors[key])
                            if (affected.Add(peer)) queue.Enqueue(peer);
            }

            Dictionary<TKey, int> used = [];
            foreach (var owner in affected.Where(claims.ContainsKey)
                .OrderByDescending(o => demand.GetValueOrDefault(o).Priority)
                .ThenBy(o => claims[o].Rank).ThenBy(o => o, Owners))
            {
                var keys = claims[owner].Keys;
                int need = demand.TryGetValue(owner, out var d) ? Math.Min(keys.Length, d.Limit) : keys.Length;
                List<TKey> taken = [];
                foreach (var key in keys)
                {
                    if (taken.Count == need) break;
                    int count = used.GetValueOrDefault(key);
                    if (count >= capacity.GetValueOrDefault(key, 1)) continue;
                    taken.Add(key);
                }
                // Tentative choices do not consume capacity until the owner accepts the set.
                if (taken.Count < Policy(owner).Minimum) taken.Clear();
                foreach (var key in taken) used[key] = used.GetValueOrDefault(key) + 1;
                if (taken.Count != 0) awarded.Add(owner, taken);
                if (taken.Count < need) missing.Add(owner, need - taken.Count);
            }
        }
        catch
        {
            lifetime.Failed = true;
            throw;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<(TKey Key, TOwner Owner)> Awards()
    {
        using var read = lifetime.Read();
        return awarded.SelectMany(p => p.Value.Select(key => (Key: key, Owner: p.Key)))
            .OrderBy(x => x.Key, Keys).ThenBy(x => x.Owner, Owners).ToArray();
    }

    /// <inheritdoc/>
    public IReadOnlyList<(TOwner Owner, int Missing)> Shortages()
    {
        using var read = lifetime.Read();
        return missing.OrderBy(p => p.Key, Owners).Select(p => (p.Key, p.Value)).ToArray();
    }
}
