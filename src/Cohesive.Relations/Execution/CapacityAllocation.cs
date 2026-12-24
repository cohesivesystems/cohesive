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
    /// <summary>Allow or block a claimed key without changing demand. Defaults to eligible.</summary>
    void SetEligible(TOwner owner, TKey key, bool eligible);
    /// <summary>Replace the distinct shared resources consumed by each award of this key.
    /// Each consumes one slot in addition to key capacity. Empty removes all links.</summary>
    void SetResources(TKey key, IEnumerable<TKey> resources);
    /// <summary>Set a nonnegative shared limit. Resource IDs are independent of key IDs.
    /// Defaults to unlimited.</summary>
    void SetResourceCapacity(TKey resource, int slots);
    /// <summary>Replace disjoint all-or-nothing groups for this owner. Try once at the
    /// first claimed member in preference order. Every member must be claimed and eligible.
    /// Other keys remain independent. Empty clears all groups.</summary>
    void SetAtomicProposals(TOwner owner, IEnumerable<IEnumerable<TKey>> proposals);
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
    readonly HashSet<(TOwner, TKey)> blocked = [];
    readonly Dictionary<TKey, HashSet<TKey>> resources = [];
    readonly Dictionary<TKey, HashSet<TKey>> consumers = [];
    readonly Dictionary<TKey, int> limits = [];
    readonly Dictionary<TOwner, Dictionary<TKey, HashSet<TKey>>> groups = [];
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

    /// <inheritdoc/>
    public void SetEligible(TOwner owner, TKey key, bool eligible)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(key);
        using var edit = lifetime.Read();
        bool changed = eligible ? blocked.Remove((owner, key)) : blocked.Add((owner, key));
        if (changed && competitors.TryGetValue(key, out var peers) && peers.Contains(owner))
            Rebalance([owner]);
    }

    /// <inheritdoc/>
    public void SetAtomicProposals(TOwner owner, IEnumerable<IEnumerable<TKey>> proposals)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(proposals);
        using var edit = lifetime.Read();
        Dictionary<TKey, HashSet<TKey>> byMember = [];
        foreach (var proposal in proposals)
        {
            var members = Capture(proposal);
            foreach (var key in members)
                if (!byMember.TryAdd(key, members))
                    throw new ArgumentException("Atomic proposals must be disjoint.", nameof(proposals));
        }
        if (byMember.Count == 0) groups.Remove(owner);
        else groups[owner] = byMember;
        if (claims.ContainsKey(owner)) Rebalance([owner]);
    }

    static HashSet<TKey> Capture(IEnumerable<TKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        HashSet<TKey> result = [];
        foreach (var key in keys)
        {
            ArgumentNullException.ThrowIfNull(key);
            result.Add(key);
        }
        return result;
    }

    /// <inheritdoc/>
    public void SetResources(TKey key, IEnumerable<TKey> resources)
    {
        ArgumentNullException.ThrowIfNull(key);
        using var edit = lifetime.Read();
        var next = Capture(resources);
        var owners = competitors.GetValueOrDefault(key);
        HashSet<TOwner> seeds = owners == null ? [] : [.. owners];
        if (this.resources.Remove(key, out var old))
            foreach (var resource in old)
            {
                var members = consumers[resource];
                members.Remove(key);
                if (members.Count == 0) consumers.Remove(resource);
                // A move can split the old component. Include the remaining competitors.
                else if (owners != null && !next.Contains(resource)) seeds.UnionWith(Claimants(resource));
            }
        if (next.Count != 0) this.resources[key] = next;
        foreach (var resource in next)
        {
            if (!consumers.TryGetValue(resource, out var members)) consumers.Add(resource, members = []);
            members.Add(key);
        }
        if (owners != null) Rebalance(seeds);
    }

    IEnumerable<TOwner> Claimants(TKey resource)
    {
        if (consumers.TryGetValue(resource, out var keys))
            foreach (var key in keys)
                if (competitors.TryGetValue(key, out var owners))
                    foreach (var owner in owners) yield return owner;
    }

    /// <inheritdoc/>
    public void SetResourceCapacity(TKey resource, int slots)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentOutOfRangeException.ThrowIfNegative(slots);
        using var edit = lifetime.Read();
        if (limits.GetValueOrDefault(resource, int.MaxValue) == slots) return;
        if (slots == int.MaxValue) limits.Remove(resource);
        else limits[resource] = slots;
        Rebalance(Claimants(resource));
    }

    AllocationPolicy<TKey> Policy(TOwner owner) =>
        policies.GetValueOrDefault(owner, AllocationPolicy<TKey>.Default);

    internal void Commit(TOwner owner, RankedKeys<TOwner, TKey>.Contribution? next)
    {
        var keys = next == null ? null : Policy(owner).Order(next.Keys, Keys);
        HashSet<TOwner> seeds = [owner];
        HashSet<TKey>? detached = null;
        // Removing a bridge can split the graph. Seed every former neighbor as well.
        if (claims.Remove(owner, out var old))
            foreach (var key in old.Keys)
            {
                var peers = competitors[key];
                peers.Remove(owner);
                if (peers.Count == 0) competitors.Remove(key);
                else seeds.UnionWith(peers);
                if (peers.Count == 0 && resources.TryGetValue(key, out var shared))
                    (detached ??= []).UnionWith(shared);
            }
        if (detached != null)
            foreach (var resource in detached) seeds.UnionWith(Claimants(resource));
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
            HashSet<TKey> visited = [], visitedResources = [];
            while (queue.TryDequeue(out var owner))
            {
                awarded.Remove(owner);
                missing.Remove(owner);
                if (!claims.TryGetValue(owner, out var claim)) continue;
                foreach (var key in claim.Keys)
                {
                    if (!visited.Add(key)) continue;
                    Enqueue(competitors[key]);
                    if (resources.TryGetValue(key, out var shared))
                        foreach (var resource in shared)
                            if (visitedResources.Add(resource)) Enqueue(Claimants(resource));
                }
            }

            void Enqueue(IEnumerable<TOwner> peers)
            {
                foreach (var peer in peers)
                    if (affected.Add(peer)) queue.Enqueue(peer);
            }

            Dictionary<TKey, int> used = [], occupied = [];
            foreach (var owner in affected.Where(claims.ContainsKey)
                .OrderByDescending(o => demand.GetValueOrDefault(o).Priority)
                .ThenBy(o => claims[o].Rank).ThenBy(o => o, Owners))
            {
                var keys = claims[owner].Keys;
                int need = demand.TryGetValue(owner, out var d) ? Math.Min(keys.Length, d.Limit) : keys.Length;
                var taken = Choose(owner, keys, need, used, occupied);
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

    List<TKey> Choose(TOwner owner, TKey[] keys, int need,
        Dictionary<TKey, int> used, Dictionary<TKey, int> occupied)
    {
        List<TKey> taken = [];
        var proposals = groups.GetValueOrDefault(owner);
        HashSet<HashSet<TKey>>? attempted = proposals == null ? null : [];
        foreach (var key in keys)
        {
            if (taken.Count == need) break;
            if (proposals == null || !proposals.TryGetValue(key, out var members))
            {
                TryTake(key);
                continue;
            }
            if (!attempted!.Add(members) || members.Count > need - taken.Count) continue;
            int checkpoint = taken.Count;
            foreach (var member in members)
                if (!competitors.TryGetValue(member, out var peers) || !peers.Contains(owner) || !TryTake(member))
                {
                    Rollback(checkpoint);
                    break;
                }
        }
        if (taken.Count < Policy(owner).Minimum) Rollback(0);
        return taken;

        // Distinct claims and disjoint proposals defer key counts until owner acceptance.
        // Shared slots must be reserved immediately, even between two members of one proposal.
        bool TryTake(TKey key)
        {
            if (blocked.Contains((owner, key)) || used.GetValueOrDefault(key) >= capacity.GetValueOrDefault(key, 1))
                return false;
            if (resources.TryGetValue(key, out var shared))
            {
                foreach (var resource in shared)
                    if (occupied.GetValueOrDefault(resource) >= limits.GetValueOrDefault(resource, int.MaxValue))
                        return false;
                foreach (var resource in shared) occupied[resource] = occupied.GetValueOrDefault(resource) + 1;
            }
            taken.Add(key);
            return true;
        }

        void Rollback(int checkpoint)
        {
            for (int i = checkpoint; i < taken.Count; i++)
                if (resources.TryGetValue(taken[i], out var shared))
                    foreach (var resource in shared) occupied[resource]--;
            taken.RemoveRange(checkpoint, taken.Count - checkpoint);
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
