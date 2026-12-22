namespace Cohesive.Relations.Execution;

/// <summary>
/// Maintains independent latest-starting active winners per group. Each (group, id)
/// identifies one replaceable interval. Equal starts prefer the lowest id.
/// </summary>
/// <remarks>
/// Register consumers before writing. Use immutable keys and a total id order consistent
/// with equality. Predicates must be pure. Consumers share snapshots and must treat them
/// as read-only. Serialize calls and discard the window and consumers after a callback failure.
/// </remarks>
public sealed class LatestWindow<TGroup, TId, TValue>
    where TGroup : notnull where TId : notnull where TValue : class
{
    sealed record Entry(TId Id, long From, TValue Value);
    readonly IncrementalWindow<(TGroup Group, TId Id), Entry> clock;
    readonly Dictionary<(TGroup, TId), Entry> active = [];
    readonly List<Selection> selections = [];
    readonly IComparer<Entry> order;
    bool started, busy, failed;

    /// <summary>Capture supported DTOs automatically, or supply a stable custom snapshot.</summary>
    public LatestWindow(IComparer<TId> tieBreak, long initialTick = 0, Func<TValue, TValue>? capture = null)
    {
        ArgumentNullException.ThrowIfNull(tieBreak);
        capture ??= WindowSnapshot<TValue>.Capture.Value;
        order = Comparer<Entry>.Create((a, b) =>
        {
            var start = b.From.CompareTo(a.From);
            return start != 0 ? start : tieBreak.Compare(a.Id, b.Id);
        });
        clock = new(Change, row => row with
        {
            Value = capture(row.Value) ?? throw new InvalidOperationException("A snapshot cannot be null.")
        }, initialTick);
    }

    /// <summary>Subscribe to winner replacements, including null on loss of the final eligible row.</summary>
    public LatestWindow<TGroup, TId, TValue> Select(Action<TGroup, TValue?> replace, Func<TValue, bool>? where = null)
    {
        ArgumentNullException.ThrowIfNull(replace);
        if (started) throw new InvalidOperationException("Register selections before using the window.");
        selections.Add(new(order, replace, where));
        return this;
    }

    /// <summary>Replace one interval or cancel it with null. Endpoints are ignored for cancellation.</summary>
    public void Replace(TGroup group, TId id, TValue? value, long from, long until)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(id);
        Enter();
        try
        {
            clock.Replace((group, id), value is null ? null : new(id, from, value), from, until);
            Flush();
        }
        finally { busy = false; }
    }

    /// <summary>Advance monotonically and emit at most one final change per affected group and selection.</summary>
    public void AdvanceTo(long tick)
    {
        Enter();
        try
        {
            clock.AdvanceTo(tick);
            Flush();
        }
        finally { busy = false; }
    }

    /// <summary>The current logical time.</summary>
    public long Tick => clock.Tick;

    void Enter()
    {
        if (failed) throw new InvalidOperationException("Rebuild the window and consumers after failure.");
        if (busy) throw new InvalidOperationException("Callbacks cannot reenter the window.");
        if (selections.Count == 0) throw new InvalidOperationException("Register a selection first.");
        started = busy = true;
    }

    void Change((TGroup Group, TId Id) key, Entry? next)
    {
        try
        {
            active.Remove(key, out var old);
            if (next is not null) active.Add(key, next);
            foreach (var selection in selections) selection.Change(key.Group, old, next);
        }
        catch { failed = true; throw; }
    }

    void Flush()
    {
        try
        {
            foreach (var selection in selections) selection.Flush();
        }
        catch { failed = true; throw; }
    }

    sealed class Selection(IComparer<Entry> comparer, Action<TGroup, TValue?> publish, Func<TValue, bool>? eligible)
    {
        readonly Dictionary<TGroup, SortedSet<Entry>> groups = [];
        readonly Dictionary<TGroup, Entry?> before = [];

        public void Change(TGroup group, Entry? old, Entry? next)
        {
            groups.TryGetValue(group, out var rows);
            // Remember the original winner even when several edges coincide or a jump skips ticks.
            before.TryAdd(group, rows?.Min);
            if (old is not null) rows?.Remove(old);
            if (next is not null && (eligible is null || eligible(next.Value)))
            {
                if (rows is null) groups.Add(group, rows = new(comparer));
                if (!rows.Add(next)) throw new InvalidOperationException("The tie-breaker must distinguish distinct ids.");
            }
            if (rows?.Count == 0) groups.Remove(group);
        }

        public void Flush()
        {
            foreach (var (group, previous) in before)
            {
                var winner = groups.GetValueOrDefault(group)?.Min;
                if (!ReferenceEquals(previous, winner)) publish(group, winner?.Value);
            }
            before.Clear();
        }
    }
}
