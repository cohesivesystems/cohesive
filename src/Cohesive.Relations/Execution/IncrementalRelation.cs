using System.Linq.Expressions;

namespace Cohesive.Relations.Execution;

/// <summary>
/// One serial execution. Declare reports before edits. Selectors must be pure and selected
/// keys and distinct values immutable. Change an identity by removing the old owner first.
/// </summary>
public sealed class IncrementalRelation<TOwner, T> where TOwner : notnull where T : class
{
    readonly Func<T, TOwner> identity;
    readonly CompiledWindow<T>? predicate;
    readonly IncrementalWindow<TOwner, object?[]>? schedule;
    readonly List<(Func<T, object?> Capture, Action<TOwner, object?> Commit)> branches = [];
    readonly RelationLifetime lifetime = new();

    internal IncrementalRelation(Func<T, TOwner> identity, CompiledWindow<T>? predicate, long initialTick)
    {
        this.identity = identity;
        this.predicate = predicate;
        if (predicate != null)
            schedule = new(Publish, static contributions => contributions, initialTick);
        Rows = new(lifetime, (capture, commit) => branches.Add((capture, commit)));
    }

    internal RelationLifetime Lifetime => lifetime;

    /// <summary>Source of all output branches. Each grouping can serve several projections.</summary>
    public IncrementalRows<TOwner, T> Rows { get; }

    /// <summary>The underlying time predicate, absent for a plain source.</summary>
    public IR.TemporalPointInIntervalMatch? Membership => predicate?.Match;

    /// <summary>Current clock input, absent for a plain source.</summary>
    public long? Tick => schedule?.Tick;

    /// <summary>Pending transitions across all branches, at most one per owner.</summary>
    public int BoundaryCount => schedule?.BoundaryCount ?? 0;

    /// <summary>Capture the new contributions before retracting any old contributions.</summary>
    public void Replace(T row)
    {
        ArgumentNullException.ThrowIfNull(row);
        using var edit = lifetime.Edit();
        var key = identity(row);
        ArgumentNullException.ThrowIfNull(key);
        var (from, until) = predicate?.Bounds(row) ?? default;
        if (schedule != null)
        {
            if (from >= until)
                throw new ArgumentOutOfRangeException(nameof(row), "Expected From less than Until.");
            if (until <= schedule.Tick)
            {
                schedule.Replace(key, null, 0, 0);
                return;
            }
        }

        // Evaluate all selectors now, including future rows. No caller-owned list is retained.
        var changes = new object?[branches.Count];
        for (int i = 0; i < changes.Length; i++)
            changes[i] = branches[i].Capture(row);
        if (schedule == null)
            Publish(key, changes);
        else
            schedule.Replace(key, changes, from, until);
    }

    /// <summary>Cancel any pending activation and retract all active contributions.</summary>
    public void Remove(TOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        using var edit = lifetime.Edit();
        if (schedule == null)
            Publish(owner, null);
        else
            schedule.Replace(owner, null, 0, 0);
    }

    /// <summary>Process only due transitions. No intermediate snapshots are emitted.</summary>
    public void AdvanceTo(long tick)
    {
        if (schedule == null)
            throw new InvalidOperationException("This relation has no clock.");
        using var edit = lifetime.Edit();
        schedule.AdvanceTo(tick);
    }

    void Publish(TOwner owner, object?[]? changes)
    {
        try
        {
            for (int i = 0; i < branches.Count; i++)
                branches[i].Commit(owner, changes?[i]);
        }
        catch
        {
            // Broken equality or hashing can leave a subset applied. Never expose a partial snapshot.
            lifetime.Failed = true;
            throw;
        }
    }
}

internal sealed class RelationLifetime
{
    bool busy;
    bool started;
    internal bool Failed;
    internal Action? CheckParent;

    internal void Configuring()
    {
        CheckParent?.Invoke();
        if (started || busy)
            throw new InvalidOperationException("Declare all reports before starting the relation.");
    }

    internal Lease Edit()
    {
        var lease = Read();
        started = true;
        return lease;
    }

    internal Lease Read()
    {
        if (Failed)
            throw new InvalidOperationException("A contribution failed during publication. Rebuild the relation.");
        if (busy)
            throw new InvalidOperationException("Cannot reenter an incremental relation.");
        busy = true;
        return new(this);
    }

    internal readonly struct Lease(RelationLifetime owner) : IDisposable
    {
        public void Dispose() => owner.busy = false;
    }
}

/// <summary>Row transformations propagated to every downstream grouping.</summary>
public sealed class IncrementalRows<TOwner, T> where TOwner : notnull where T : class
{
    readonly RelationLifetime lifetime;
    readonly Action<Func<T, object?>, Action<TOwner, object?>> bind;

    internal IncrementalRows(RelationLifetime lifetime, Action<Func<T, object?>, Action<TOwner, object?>> bind)
        => (this.lifetime, this.bind) = (lifetime, bind);

    internal void Observe(Action<TOwner, T?> replace)
    {
        lifetime.Configuring();
        bind(static row => row, (key, value) => replace(key, (T?)value));
    }

    /// <summary>Leaving the predicate retracts the previous row.</summary>
    public IncrementalRows<TOwner, T> Where(Expression<Func<T, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var include = predicate.Compile();
        return new(lifetime, (capture, commit) => bind(row => include(row) ? capture(row) : null, commit));
    }

    /// <summary>Project a required object while preserving the source owner.</summary>
    public IncrementalRows<TOwner, TResult> Select<TResult>(Expression<Func<T, TResult>> projection)
        where TResult : class
    {
        ArgumentNullException.ThrowIfNull(projection);
        var select = projection.Compile();
        return new(lifetime, (capture, commit) => bind(row => capture(select(row)), commit));
    }

    /// <summary>Expand children, retaining the parent for contextual grouping.</summary>
    public IncrementalChildren<TOwner, T, TChild> SelectMany<TChild>(Expression<Func<T, IReadOnlyList<TChild>>> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return new(lifetime, bind, rows.Compile(), null);
    }

    /// <summary>Group source rows directly, one contribution per eligible owner.</summary>
    public IncrementalGrouping<TOwner, T, TKey> GroupBy<TKey>(Expression<Func<T, TKey>> key,
        IComparer<TKey>? order = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        var select = key.Compile();
        return new IncrementalChildren<TOwner, T, T>(lifetime, bind, row => [row], null)
            .Bind((_, row) => select(row), order);
    }
}

/// <summary>Children in a single owner replacement. Filtering occurs before key selection.</summary>
public sealed class IncrementalChildren<TOwner, T, TChild> where TOwner : notnull where T : class
{
    readonly RelationLifetime lifetime;
    readonly Action<Func<T, object?>, Action<TOwner, object?>> bind;
    readonly Func<T, IReadOnlyList<TChild>> rows;
    readonly Func<TChild, bool>? include;

    internal IncrementalChildren(RelationLifetime lifetime, Action<Func<T, object?>, Action<TOwner, object?>> bind,
        Func<T, IReadOnlyList<TChild>> rows, Func<TChild, bool>? include)
        => (this.lifetime, this.bind, this.rows, this.include) = (lifetime, bind, rows, include);

    /// <summary>Restrict contributions to matching children.</summary>
    public IncrementalChildren<TOwner, T, TChild> Where(Expression<Func<TChild, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var test = predicate.Compile();
        return new(lifetime, bind, rows, include == null ? test : row => include(row) && test(row));
    }

    /// <summary>Rank distinct child keys across owners by parent rank, then owner.
    /// Parent and item filters run before claiming keys. Defaults to ascending, ordinal for strings.</summary>
    public IRankedKeys<TOwner, TKey> RankByKey<TKey>(Func<TChild, TKey> key, Func<T, long> rank,
        IComparer<TOwner>? ownerOrder = null, IComparer<TKey>? keyOrder = null, IComparer<long>? rankOrder = null)
        where TKey : notnull
    {
        var index = new RankedKeys<TOwner, TKey>(lifetime, ownerOrder, keyOrder, rankOrder);
        BindKeys(key, rank, index.Commit);
        return index;
    }

    /// <summary>Allocate filtered child keys across competing owners with configurable
    /// capacity and demand. Higher priority, lower parent rank, then lower owner wins.</summary>
    public ICapacityAllocation<TOwner, TKey> AllocateByKey<TKey>(Func<TChild, TKey> key, Func<T, long> rank)
        where TKey : notnull
    {
        var allocation = new CapacityAllocation<TOwner, TKey>(lifetime);
        BindKeys(key, rank, allocation.Commit);
        return allocation;
    }

    void BindKeys<TKey>(Func<TChild, TKey> key, Func<T, long> rank,
        Action<TOwner, RankedKeys<TOwner, TKey>.Contribution?> commit) where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(rank);
        lifetime.Configuring();
        bind(row =>
        {
            var children = rows(row);
            return RankedKeys<TOwner, TKey>.Capture(rank(row),
                (include is null ? children : children.Where(include)).Select(key));
        }, (owner, value) => commit(owner, (RankedKeys<TOwner, TKey>.Contribution?)value));
    }

    /// <summary>Group by the child alone or by a composite of parent and child fields.</summary>
    public IncrementalGrouping<TOwner, TChild, TKey> GroupBy<TKey>(Expression<Func<T, TChild, TKey>> key,
        IComparer<TKey>? order = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Bind(key.Compile(), order);
    }

    internal IncrementalGrouping<TOwner, TChild, TKey> Bind<TKey>(Func<T, TChild, TKey> key, IComparer<TKey>? order)
    {
        lifetime.Configuring();
        var groups = IncrementalGroups<TOwner, TChild, TKey>.ForProjection(include);
        bind(row => groups.Capture(rows(row), row, key), groups.Commit);
        return new(lifetime, groups, order);
    }
}
