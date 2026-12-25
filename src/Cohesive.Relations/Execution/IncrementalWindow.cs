namespace Cohesive.Relations.Execution;

/// <summary>
/// Feeds the active value per owner into a serial incremental consumer.
/// A null value retracts the owner's contribution. Use an initially empty consumer.
/// The default capture copies inferred DTO fields. A custom capture must return a stable snapshot.
/// </summary>
public sealed class IncrementalWindow<TOwner, TValue> where TOwner : notnull where TValue : class
{
    readonly Action<TOwner, TValue?> replace;
    readonly Func<TValue, TValue> capture;
    readonly Dictionary<TOwner, Entry> entries = [];
    // The ticket disambiguates simultaneous boundaries without ordering arbitrary owner keys.
    readonly SortedSet<Entry> due = new(Comparer<Entry>.Create((a, b) =>
        a.At == b.At ? a.Ticket.CompareTo(b.Ticket) : a.At.CompareTo(b.At)));
    long ticket;
    bool busy;
    bool failed;

    sealed record Entry(TOwner Owner, long At, long Until, long Ticket, TValue? Pending);

    /// <summary>Snapshot supported CLR result shapes and their nested lists at replacement time.</summary>
    /// <remarks>Pass a capture callback for custom mappings, recursive types or polymorphic values.</remarks>
    public IncrementalWindow(Action<TOwner, TValue?> replace, long initialTick = 0)
        : this(replace ?? throw new ArgumentNullException(nameof(replace)), WindowSnapshot<TValue>.Capture.Value, initialTick) { }

    /// <summary>Begin at the supplied logical time. Callbacks must not reenter this window.</summary>
    public IncrementalWindow(Action<TOwner, TValue?> replace, Func<TValue, TValue> capture, long initialTick = 0)
    {
        this.replace = replace ?? throw new ArgumentNullException(nameof(replace));
        this.capture = capture ?? throw new ArgumentNullException(nameof(capture));
        Tick = initialTick;
    }

    /// <summary>Current logical time.</summary>
    public long Tick { get; private set; }

    /// <summary>Pending activations plus expirations, one per live or future owner.</summary>
    public int BoundaryCount => due.Count;

    /// <summary>
    /// Supersede the previous interval with [from, until). Null deletes regardless of endpoints.
    /// Invalid bounds or failed capture leave the previous reservation in place.
    /// </summary>
    public void Replace(TOwner owner, TValue? value, long from, long until)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (value is not null && from >= until)
            throw new ArgumentOutOfRangeException(nameof(until));
        Enter();
        try
        {
            TValue? saved = null;
            if (value is not null && until > Tick)
            {
                saved = capture(value) ?? throw new InvalidOperationException("A snapshot cannot be null.");
                ticket = checked(ticket + 1);
            }
            bool active = entries.Remove(owner, out var old) && old.Pending is null;
            if (old is not null)
                due.Remove(old);

            if (saved is not null && from <= Tick)
            {
                Publish(owner, saved);
                Schedule(new(owner, until, until, ticket, null));
            }
            else
            {
                if (active)
                    Publish(owner, null);
                if (saved is not null)
                    Schedule(new(owner, from, until, ticket, saved));
            }
        }
        finally { busy = false; }
    }

    /// <summary>Move to the requested time. Intervals skipped entirely produce no changes.</summary>
    public void AdvanceTo(long tick)
    {
        if (tick < Tick)
            throw new ArgumentOutOfRangeException(nameof(tick));
        Enter();
        try
        {
            while (due.Min is { } next && next.At <= tick)
            {
                due.Remove(next);
                if (next.Until <= tick)
                {
                    entries.Remove(next.Owner);
                    if (next.Pending is null)
                        Publish(next.Owner, null);
                }
                else
                {
                    Publish(next.Owner, next.Pending);
                    Schedule(next with { At = next.Until, Pending = null });
                }
            }
            Tick = tick;
        }
        finally { busy = false; }
    }

    void Schedule(Entry entry)
    {
        entries[entry.Owner] = entry;
        due.Add(entry);
    }

    void Enter()
    {
        if (failed)
            throw new InvalidOperationException("Consumer failed. Rebuild the window and consumer together.");
        if (busy)
            throw new InvalidOperationException("Window callbacks cannot reenter the window.");
        busy = true;
    }

    void Publish(TOwner owner, TValue? value)
    {
        // A consumer can update several aggregates before throwing. Retrying is unsafe.
        try { replace(owner, value); }
        catch
        {
            failed = true;
            throw;
        }
    }
}
