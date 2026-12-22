using Cohesive.Relations.IR;

namespace Cohesive.Relations.Execution;

/// <summary>A reusable point-in-interval plan with typed accessors for the two source fields.</summary>
public sealed class CompiledWindow<TRow> where TRow : class
{
    readonly Func<TRow, long> from;
    readonly Func<TRow, long> until;

    internal CompiledWindow(TemporalPointInIntervalMatch match, Func<TRow, long> from, Func<TRow, long> until)
        => (Match, this.from, this.until) = (match, from, until);

    /// <summary>Symbolic clock parameter and bounds inferred from the filter.</summary>
    public TemporalPointInIntervalMatch Match { get; }

    internal (long From, long Until) Bounds(TRow row) => (from(row), until(row));

    /// <summary>Open independent serial state with automatic shape-based row capture.</summary>
    public WindowedRelation<TOwner, TRow> Open<TOwner>(Action<TOwner, TRow?> replace,
        long initialTick = 0) where TOwner : notnull =>
        new(new(replace, initialTick), from, until);

    /// <summary>Open independent serial state. Capture must snapshot the row without changing its bounds.</summary>
    public WindowedRelation<TOwner, TRow> Open<TOwner>(Action<TOwner, TRow?> replace,
        Func<TRow, TRow> capture, long initialTick = 0) where TOwner : notnull =>
        new(new(replace, capture, initialTick), from, until);
}

/// <summary>Maintain the filtered relation as either source rows or logical time change.</summary>
public sealed class WindowedRelation<TOwner, TRow> where TOwner : notnull where TRow : class
{
    readonly IncrementalWindow<TOwner, TRow> window;
    readonly Func<TRow, long> from;
    readonly Func<TRow, long> until;

    internal WindowedRelation(IncrementalWindow<TOwner, TRow> window, Func<TRow, long> from, Func<TRow, long> until)
        => (this.window, this.from, this.until) = (window, from, until);

    /// <summary>Current value of the clock input.</summary>
    public long Tick => window.Tick;

    /// <summary>Number of owners with a pending activation or expiration.</summary>
    public int BoundaryCount => window.BoundaryCount;

    /// <summary>Replace one source row, or remove it with null. Bounds are read only at ingestion.</summary>
    public void Replace(TOwner owner, TRow? row) => window.Replace(owner, row,
        row is null ? 0 : from(row), row is null ? 0 : until(row));

    /// <summary>Move the clock forward and propagate only changes at due boundaries.</summary>
    public void AdvanceTo(long tick) => window.AdvanceTo(tick);
}
