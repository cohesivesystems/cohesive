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
    CorrectionsState? corrections;

    // Keep original intervals separate from effective values. Resolve each touched pair
    // once, after all layers have crossed the same clock boundary.
    sealed class CorrectionsState
    {
        public readonly Dictionary<(TGroup, TId), Entry> Bases = [];
        public readonly HashSet<(TGroup, TId)> Changed = [];
        public readonly List<Func<(TGroup, TId), TValue, TValue>> Layers = [];
        public readonly List<Action<long>> Clocks = [];
    }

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
        clock = new(BaseChanged, row => row with
        {
            Value = capture(row.Value) ?? throw new InvalidOperationException("A snapshot cannot be null.")
        }, initialTick);
    }

    /// <summary>Subscribe to winner replacements, including null on loss of the final eligible row.</summary>
    public LatestWindow<TGroup, TId, TValue> Select(Action<TGroup, TValue?> replace, Func<TValue, bool>? where)
        => Select(replace, where, null);

    /// <summary>Filter candidates with where, then suppress a winner with afterSelection without fallback.</summary>
    public LatestWindow<TGroup, TId, TValue> Select(Action<TGroup, TValue?> replace,
        Func<TValue, bool>? where = null, Func<TValue, bool>? afterSelection = null)
    {
        ArgumentNullException.ThrowIfNull(replace);
        return SelectWithStart((group, value, _) => replace(group, value), where, afterSelection);
    }

    /// <summary>Publish the selected row with its original interval start, or null and zero on loss.</summary>
    public LatestWindow<TGroup, TId, TValue> SelectWithStart(Action<TGroup, TValue?, long> replace,
        Func<TValue, bool>? where = null, Func<TValue, bool>? afterSelection = null)
    {
        ArgumentNullException.ThrowIfNull(replace);
        CheckRegistration();
        selections.Add(new(order, replace, where, afterSelection));
        return this;
    }

    internal void CheckRegistration()
    {
        if (started) throw new InvalidOperationException("Register selections before using the window.");
    }

    /// <summary>Attach an independently ranked correction layer before writing. Active layers
    /// transform captured base values in registration order without changing identity or rank.</summary>
    /// <remarks>Use a pure merge function and treat snapshots as immutable. An edit can precede
    /// the base and survives its removal. Only the parent advances time.</remarks>
    public EffectiveCorrections<TGroup, TId, TRevision, TEdit> Corrections<TRevision, TEdit>(
        IComparer<TRevision> tieBreak, Func<TValue, TEdit, TValue> merge, Func<TEdit, TEdit>? capture = null)
        where TRevision : notnull where TEdit : class
    {
        ArgumentNullException.ThrowIfNull(merge);
        if (started) throw new InvalidOperationException("Register corrections before using the window.");
        var edits = new LatestWindow<(TGroup, TId), TRevision, TEdit>(tieBreak, Tick, capture);
        var state = corrections ??= new();
        Dictionary<(TGroup, TId), TEdit> current = [];
        edits.Select((key, edit) =>
        {
            if (edit is null) current.Remove(key);
            else current[key] = edit;
            state.Changed.Add(key);
        });
        state.Clocks.Add(edits.AdvanceTo);
        state.Layers.Add((key, value) => current.TryGetValue(key, out var edit)
            ? merge(value, edit) ?? throw new InvalidOperationException("A correction must return a value.")
            : value);
        return new((group, id, revision, edit, from, until) =>
        {
            Enter();
            try
            {
                edits.Replace((group, id), revision, edit, from, until);
                Flush();
            }
            catch when (edits.failed) { failed = true; throw; }
            finally { busy = false; }
        });
    }

    void BaseChanged((TGroup, TId) key, Entry? next)
    {
        if (corrections is null)
        {
            Change(key, next);
            return;
        }
        if (next is null) corrections.Bases.Remove(key);
        else corrections.Bases[key] = next;
        corrections.Changed.Add(key);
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
            if (corrections is not null)
            {
                try { foreach (var advance in corrections.Clocks) advance(tick); }
                catch { failed = true; throw; }
            }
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
            if (corrections is not null)
            {
                foreach (var key in corrections.Changed)
                {
                    if (!corrections.Bases.TryGetValue(key, out var basis))
                    {
                        if (active.ContainsKey(key)) Change(key, null);
                        continue;
                    }
                    var value = basis.Value;
                    foreach (var layer in corrections.Layers) value = layer(key, value);
                    Change(key, basis with { Value = value });
                }
                corrections.Changed.Clear();
            }
            foreach (var selection in selections) selection.Flush();
        }
        catch { failed = true; throw; }
    }

    sealed class Selection(IComparer<Entry> comparer, Action<TGroup, TValue?, long> publish, Func<TValue, bool>? eligible,
        Func<TValue, bool>? afterSelection)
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
                if (ReferenceEquals(previous, winner)) continue;
                if (afterSelection != null)
                {
                    if (winner != null && !afterSelection(winner.Value)) winner = null;
                    if (winner == null && (previous == null || !afterSelection(previous.Value))) continue;
                }
                publish(group, winner?.Value, winner?.From ?? 0);
            }
            before.Clear();
        }
    }
}
