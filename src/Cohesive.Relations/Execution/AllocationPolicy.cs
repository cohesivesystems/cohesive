namespace Cohesive.Relations.Execution;

/// <summary>Immutable owner-specific choice order and award acceptance.
/// Compose in either order. Each operation replaces just its own rule.</summary>
public sealed class AllocationPolicy<TKey> where TKey : notnull
{
    readonly Dictionary<TKey, int>? positions;

    AllocationPolicy(Dictionary<TKey, int>? positions, int minimum)
        => (this.positions, Minimum) = (positions, minimum);

    /// <summary>Ascending key order and no minimum. Also resets an owner's policy.</summary>
    public static AllocationPolicy<TKey> Default { get; } = new(null, 0);

    /// <summary>Minimum acceptable award count, independent of the demand ceiling.</summary>
    public int Minimum { get; }

    /// <summary>Try claimed keys in first occurrence order, then remaining keys in ascending
    /// order. Capture the sequence now. Preferences never add claims.</summary>
    public AllocationPolicy<TKey> Prefer(IEnumerable<TKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        Dictionary<TKey, int> order = [];
        foreach (var key in keys)
        {
            ArgumentNullException.ThrowIfNull(key);
            order.TryAdd(key, order.Count);
        }
        return order.Count == 0 ? Default.RequireAtLeast(Minimum) : new(order, Minimum);
    }

    /// <summary>Accept no awards if fewer than this many can be allocated.
    /// A negative minimum is invalid. A minimum above demand prevents any award.</summary>
    public AllocationPolicy<TKey> RequireAtLeast(int minimum)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minimum);
        return minimum == 0 && positions == null ? Default : new(positions, minimum);
    }

    internal TKey[] Order(IEnumerable<TKey> keys, IComparer<TKey> comparer) =>
        positions == null ? keys.Order(comparer).ToArray() :
            keys.OrderBy(key => positions.GetValueOrDefault(key, int.MaxValue)).ThenBy(key => key, comparer).ToArray();
}
