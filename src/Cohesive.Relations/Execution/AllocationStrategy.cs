namespace Cohesive.Relations.Execution;

/// <summary>Immutable owner selection rules. Preference and minimum remain independent.
/// Callbacks must be synchronous, deterministic and depend only on supplied data
/// and immutable captures. Replace the strategy to change captured inputs.</summary>
public sealed class AllocationStrategy<TKey> where TKey : notnull
{
    internal sealed record Choice(TKey[][] Options, bool Required);
    internal readonly Dictionary<TKey, Choice> Choices;
    internal readonly int RequiredCount;
    internal readonly Func<AllocationTurn<TKey>, bool>? Select;
    internal readonly Func<IReadOnlyList<TKey>, bool>? Accept;

    AllocationStrategy(Dictionary<TKey, Choice> choices, int requiredCount,
        Func<AllocationTurn<TKey>, bool>? select, Func<IReadOnlyList<TKey>, bool>? accept)
        => (Choices, RequiredCount, Select, Accept) = (choices, requiredCount, select, accept);

    /// <summary>Use the owner's standing atomic proposals and singleton fallback.</summary>
    public static AllocationStrategy<TKey> Default { get; } = new([], 0, null, null);

    /// <summary>Add one choice among ordered atomic sets. At the first claimed member
    /// of their union, try each set until one fits. Skip the rest of the union.
    /// Sets may overlap within one call. Separate calls must have disjoint domains.
    /// A required choice must succeed even if no member is claimed. Empty outer input
    /// adds no rule. Any explicit choice replaces the standing proposals.</summary>
    public AllocationStrategy<TKey> FirstFeasible(IEnumerable<IEnumerable<TKey>> alternatives, bool required = false)
    {
        ArgumentNullException.ThrowIfNull(alternatives);
        if (Select != null) throw new InvalidOperationException("Custom selection replaces declarative choices.");
        var options = alternatives.Select(Capture).ToArray();
        if (options.Length == 0) return this;
        var choices = new Dictionary<TKey, Choice>(Choices);
        var choice = new Choice(options, required);
        foreach (var key in options.SelectMany(x => x).Distinct())
            if (!choices.TryAdd(key, choice))
                throw new ArgumentException("Separate choices must have disjoint keys.", nameof(alternatives));
        return new(choices, RequiredCount + (required ? 1 : 0), null, Accept);

        static TKey[] Capture(IEnumerable<TKey> keys)
        {
            ArgumentNullException.ThrowIfNull(keys);
            var batch = keys.Distinct().ToArray();
            if (batch.Length == 0 || batch.Any(k => k is null))
                throw new ArgumentException("Each alternative needs at least one key and no nulls.", nameof(alternatives));
            return batch;
        }
    }

    /// <summary>Use a synchronous C# selector instead of automatic selection.
    /// Return false to release all provisional awards. Capacity and minimum still apply.</summary>
    public static AllocationStrategy<TKey> Custom(Func<AllocationTurn<TKey>, bool> select)
    {
        ArgumentNullException.ThrowIfNull(select);
        return new([], 0, select, null);
    }

    /// <summary>Require an additional final acceptance condition. All conditions must hold.</summary>
    public AllocationStrategy<TKey> Require(Func<IReadOnlyList<TKey>, bool> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        var prior = Accept;
        return new(Choices, RequiredCount, Select, prior == null ? condition : keys => prior(keys) && condition(keys));
    }
}

/// <summary>A single synchronous owner decision. Only TryTake can reserve capacity.</summary>
public sealed class AllocationTurn<TKey> where TKey : notnull
{
    readonly int thread = Environment.CurrentManagedThreadId;
    Func<TKey[], bool>? reserve;
    bool busy;

    internal AllocationTurn(TKey[] keys, int need, List<TKey> taken, Func<TKey[], bool> reserve)
        => (Keys, Need, Taken, this.reserve) = (Array.AsReadOnly(keys), need, taken.AsReadOnly(), reserve);

    /// <summary>Distinct claims in current preference order, including blocked keys.</summary>
    public IReadOnlyList<TKey> Keys { get; }
    /// <summary>Claims capped by the owner's demand ceiling.</summary>
    public int Need { get; }
    /// <summary>Read-only view of tentative awards for this turn.</summary>
    public IReadOnlyList<TKey> Taken { get; }

    /// <summary>Atomically take a nonempty set of distinct keys, ignoring duplicates within
    /// this request. Returns false for unavailable, unclaimed or already taken keys and
    /// insufficient remaining demand. Only valid during the synchronous selector.</summary>
    public bool TryTake(params TKey[] keys)
    {
        if (reserve == null || busy || thread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Reservation requires the active synchronous allocation turn.");
        ArgumentNullException.ThrowIfNull(keys);
        busy = true;
        try
        {
            return reserve(keys.Distinct().ToArray());
        }
        finally { busy = false; }
    }

    internal void Close() => reserve = null;
}
