namespace Cohesive.Relations.Execution;

/// <summary>
/// Maintains grouped counts over replaceable sets of rows. Use one instance per serial consumer.
/// Owner, group and selected distinct keys must have stable equality and hash codes.
/// Selectors must be pure. Only selected values are retained, never the input collection.
/// </summary>
public sealed class IncrementalGroups<TOwner, TRow, TKey>
    where TOwner : notnull
{
    readonly Func<TRow, TKey>? selectKey;
    readonly Func<TRow, bool>? include;

    /// <summary>Group rows by the selected key.</summary>
    public IncrementalGroups(Func<TRow, TKey> groupBy)
        => selectKey = groupBy ?? throw new ArgumentNullException(nameof(groupBy));

    /// <summary>Apply a pure row predicate before selecting keys or computing any measure.
    /// Replacing an owner with only excluded rows removes its contributions.</summary>
    public IncrementalGroups(Func<TRow, TKey> groupBy, Func<TRow, bool> where) : this(groupBy)
        => include = where ?? throw new ArgumentNullException(nameof(where));

    // The contextual facade supplies a typed selector directly to ReplaceCore.
    IncrementalGroups(Func<TRow, bool>? predicate) => include = predicate;

    internal static IncrementalGroups<TOwner, TRow, TKey> ForProjection(Func<TRow, bool>? predicate) =>
        new(predicate: predicate);

    // A rejected expression must not leave partially registered selectors on another report.
    internal TResult Configure<TResult>(Func<TResult> declare)
    {
        EnsureConfigurable();
        int width = countWidth, count = columns.Count;
        try { return declare(); }
        catch
        {
            columns.RemoveRange(count, columns.Count - count);
            countWidth = width;
            throw;
        }
    }

    /// <summary>
    /// Group rows using context supplied once per owner replacement. The owner remains the
    /// replacement identity. Only selected keys and values survive the call.
    /// </summary>
    public sealed class WithContext<TContext>
    {
        readonly IncrementalGroups<TOwner, TRow, TKey> groups;
        readonly Func<TContext, TRow, TKey> select;

        /// <summary>Select a group key from the current owner context and each row.</summary>
        public WithContext(Func<TContext, TRow, TKey> groupBy)
        {
            select = groupBy ?? throw new ArgumentNullException(nameof(groupBy));
            groups = new(predicate: null);
        }

        /// <summary>Apply a pure row predicate before contextual grouping and all measures.
        /// Replacing an owner with only excluded rows removes its contributions.</summary>
        public WithContext(Func<TContext, TRow, TKey> groupBy, Func<TRow, bool> where)
        {
            select = groupBy ?? throw new ArgumentNullException(nameof(groupBy));
            groups = new(predicate: where ?? throw new ArgumentNullException(nameof(where)));
        }

        /// <summary>Count distinct non-null values in each group.</summary>
        public Measure CountDistinct<TValue>(Func<TRow, TValue> selector) => groups.CountDistinct(selector);

        /// <summary>Count matching rows including duplicates.</summary>
        public Measure CountWhere(Func<TRow, bool> predicate) => groups.CountWhere(predicate);

        /// <summary>Count owners contributing to each group.</summary>
        public Measure CountOwners() => groups.CountOwners();

        /// <summary>Count non-null values shared by at least the specified number of owners.</summary>
        public Measure CountDistinctByOwnerThreshold<TValue>(Func<TRow, TValue> selector, int minimumOwners)
            => groups.CountDistinctByOwnerThreshold(selector, minimumOwners);

        /// <summary>Filter only the derived measures.</summary>
        public Selection Where(Func<TRow, bool> predicate) => groups.Where(predicate);

        /// <summary>Select non-null values for distinct and owner counts.</summary>
        public ValueSelection Values<TValue>(Func<TRow, TValue> select) => groups.Values(select);

        /// <summary>Replace one owner's rows and context. Null or empty rows remove its old contributions.</summary>
        public void Replace(TOwner owner, TContext context, IReadOnlyList<TRow>? rows)
            => groups.ReplaceCore(owner, rows, context, select);

        /// <summary>Project live groups in the specified order without scanning owners.</summary>
        public IReadOnlyList<TResult> Snapshot<TResult>(Func<TKey, Counts, TResult> project, IComparer<TKey>? order = null)
            => groups.Snapshot(project, order);
    }

    readonly Dictionary<TOwner, Contribution> owners = [];
    readonly Dictionary<Key, Bucket> groups = [];
    Bucket[]? ordered;
    IComparer<TKey>? cachedOrder;

    // One input column can update multiple output counts.
    readonly List<Column> columns = [];
    int countWidth;
    bool started;
    bool busy;

    // Wrap nullable keys so null never needs a sentinel in the user's value domain.
    readonly record struct Key(TKey Value);
    sealed class Contribution(int capacity, int columns)
    {
        public readonly Key[] Keys = new Key[capacity];
        public readonly object?[] Values = new object?[checked(capacity * columns)];
        public int Count;

        // Compare the same input column in earlier accepted rows. Measure indices
        // can span several output thresholds, so use the capture stride instead.
        public bool Contains(Key key, int offset, object value)
        {
            for (int i = Count - 2; i >= 0; i--)
            {
                offset -= columns;
                if (Keys[i].Equals(key) && Equals(Values[offset], value))
                    return true;
            }
            return false;
        }
    }

    sealed class Bucket(Key key, int width)
    {
        public readonly Key Key = key;
        public int Rows;
        public readonly int[] Counts = new int[width];
        public readonly Dictionary<(int Column, object Value), int> Frequencies = [];
    }

    // Threshold zero counts contributions directly. A positive threshold tracks frequency.
    sealed record Column(int Index, Func<TRow, object?> Select, int Threshold, bool PerOwner,
        Dictionary<int, Measure>? Levels = null);

    /// <summary>A count declared on a particular accumulator before its first replacement.</summary>
    public sealed class Measure
    {
        internal Measure(IncrementalGroups<TOwner, TRow, TKey> owner, int index)
            => (Owner, Index) = (owner, index);

        internal IncrementalGroups<TOwner, TRow, TKey> Owner { get; }
        internal int Index { get; }
    }

    /// <summary>Measures indexed by the declared minimum number of distinct owners.</summary>
    public sealed class OwnerThresholds
    {
        readonly Dictionary<int, Measure> levels;

        internal OwnerThresholds(Dictionary<int, Measure> levels) => this.levels = levels;

        /// <summary>Choose a measure by minimum owner count, in any order, before or during a read.</summary>
        /// <exception cref="ArgumentOutOfRangeException">The threshold was not declared.</exception>
        public Measure this[int minimumOwners] => levels.TryGetValue(minimumOwners, out var measure)
            ? measure
            : throw new ArgumentOutOfRangeException(nameof(minimumOwners), minimumOwners, "Undeclared owner threshold.");
    }

    /// <summary>Read counts only during the snapshot projection.</summary>
    public readonly ref struct Counts
    {
        readonly IncrementalGroups<TOwner, TRow, TKey> owner;
        internal readonly int[] Values;

        internal Counts(IncrementalGroups<TOwner, TRow, TKey> owner, int rows, int[] values)
        {
            this.owner = owner;
            Count = rows;
            Values = values;
        }

        /// <summary>Number of rows, including duplicates.</summary>
        public int Count { get; }

        /// <summary>Get a declared count. A measure from another instance is invalid.</summary>
        public int this[Measure measure] => measure.Owner == owner
            ? Values[measure.Index]
            : throw new ArgumentException("Measure belongs to another accumulator.", nameof(measure));
    }

    /// <summary>Count distinct non-null values per group using object equality. Empty strings count.</summary>
    public Measure CountDistinct<TValue>(Func<TRow, TValue> select)
    {
        ArgumentNullException.ThrowIfNull(select);
        return Declare(row => select(row), threshold: 1);
    }

    /// <summary>Count each matching row, including duplicates.</summary>
    public Measure CountWhere(Func<TRow, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return Declare(row => predicate(row) ? string.Empty : null);
    }

    /// <summary>Count owners with at least one row in each group, regardless of duplicates.</summary>
    public Measure CountOwners() => Declare(static _ => string.Empty, perOwner: true);

    /// <summary>
    /// Count distinct non-null values contributed by at least <paramref name="minimumOwners"/>
    /// different owners in the group. Repeated values from one owner count once.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The minimum must be positive.</exception>
    public Measure CountDistinctByOwnerThreshold<TValue>(Func<TRow, TValue> select, int minimumOwners)
    {
        ArgumentNullException.ThrowIfNull(select);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumOwners);
        // A single occurrence already proves that at least one owner contributed.
        return Declare(row => select(row), threshold: minimumOwners, perOwner: minimumOwners > 1);
    }

    /// <summary>Filter derived measures without changing group membership.</summary>
    public Selection Where(Func<TRow, bool> predicate) =>
        new(this, predicate ?? throw new ArgumentNullException(nameof(predicate)));

    /// <summary>Project values once per row for a distinct or owner-frequency measure.</summary>
    public ValueSelection Values<TValue>(Func<TRow, TValue> select)
    {
        ArgumentNullException.ThrowIfNull(select);
        return new(this, row => select(row));
    }

    /// <summary>A reusable filter applied after the group's eligibility rule.</summary>
    public sealed class Selection
    {
        readonly IncrementalGroups<TOwner, TRow, TKey> owner;
        readonly Func<TRow, bool> include;

        internal Selection(IncrementalGroups<TOwner, TRow, TKey> owner, Func<TRow, bool> include)
            => (this.owner, this.include) = (owner, include);

        /// <summary>Count matching rows, including duplicates.</summary>
        public Measure Count() => owner.CountWhere(include);

        /// <summary>Count owners with at least one matching row in a group.</summary>
        public Measure CountOwners() => owner.Declare(row => include(row) ? string.Empty : null, perOwner: true);

        /// <summary>Only invoke the selector for matching rows.</summary>
        public ValueSelection Values<TValue>(Func<TRow, TValue> select)
        {
            ArgumentNullException.ThrowIfNull(select);
            return new(owner, row => include(row) ? select(row) : null);
        }
    }

    /// <summary>Non-null values contributed by eligible rows in each group.</summary>
    public sealed class ValueSelection
    {
        readonly IncrementalGroups<TOwner, TRow, TKey> owner;
        readonly Func<TRow, object?> select;

        internal ValueSelection(IncrementalGroups<TOwner, TRow, TKey> owner, Func<TRow, object?> select)
            => (this.owner, this.select) = (owner, select);

        /// <summary>Count distinct values regardless of frequency.</summary>
        public Measure CountDistinct() => owner.Declare(select, threshold: 1);

        /// <summary>Count distinct values at each positive owner minimum using one shared membership index.</summary>
        public OwnerThresholds CountByMinimumOwners(params int[] minimumOwners) =>
            owner.DeclareLevels(select, minimumOwners);
    }

    OwnerThresholds DeclareLevels(Func<TRow, object?> select, int[] minimumOwners)
    {
        ArgumentNullException.ThrowIfNull(minimumOwners);
        EnsureConfigurable();
        if (minimumOwners.Length == 0)
            throw new ArgumentException("Declare at least one threshold.", nameof(minimumOwners));

        var levels = new Dictionary<int, Measure>(minimumOwners.Length);
        foreach (var minimum in minimumOwners)
        {
            if (minimum <= 0)
                throw new ArgumentOutOfRangeException(nameof(minimumOwners), minimum, "Thresholds must be positive.");
            if (!levels.TryAdd(minimum, new(this, countWidth + levels.Count)))
                throw new ArgumentException("Thresholds must be distinct.", nameof(minimumOwners));
        }

        columns.Add(new(countWidth, select, Threshold: 1, PerOwner: true, Levels: levels));
        countWidth += levels.Count;
        return new(levels);
    }

    void EnsureConfigurable()
    {
        if (started || busy)
            throw new InvalidOperationException("Declare counts before replacing rows.");
    }

    Measure Declare(Func<TRow, object?> select, int threshold = 0, bool perOwner = false)
    {
        EnsureConfigurable();
        columns.Add(new(countWidth, select, threshold, perOwner));
        return new(this, countWidth++);
    }

    /// <summary>
    /// Replace all rows for one owner. Null or empty removes it. Selection failures leave totals unchanged.
    /// Work is proportional to the old and new rows times the number of declared measures.
    /// </summary>
    public void Replace(TOwner owner, IReadOnlyList<TRow>? rows)
        => ReplaceCore(owner, rows, selectKey!, static (select, row) => select(row));

    void ReplaceCore<TContext>(TOwner owner, IReadOnlyList<TRow>? rows, TContext context,
        Func<TContext, TRow, TKey> groupBy)
    {
        ArgumentNullException.ThrowIfNull(owner);
        Enter();
        try
        {
            Commit(owner, Capture(rows, context, groupBy));
        }
        finally
        {
            busy = false;
        }
    }

    // Windowed consumers capture contributions from mutable input once, before scheduling.
    internal object? Capture<TContext>(IReadOnlyList<TRow>? rows, TContext context,
        Func<TContext, TRow, TKey> groupBy)
    {
        // Capture before retracting. An input buffer may be reused immediately after this call.
        int length = rows?.Count ?? 0;
        Contribution? next = null;
        if (length > 0)
        {
            // One Replace covers one owner. Capture only the first occurrence so retraction
            // applies the identical membership delta without a second per-owner index.
            // Bound linear work on small inputs and retain hashing for large fan-out.
            const int scanLimit = 8;
            HashSet<(Key Group, int Column, object Value)>? seen = null;
            int offset = 0;
            for (int i = 0; i < length; i++)
            {
                var row = rows![i];
                if (include is not null && !include(row))
                    continue;
                // Allocate on the first match. Keep a dense prefix without re-evaluating the predicate.
                next ??= new(length - i, columns.Count);
                var key = new Key(groupBy(context, row));
                next.Keys[next.Count++] = key;
                foreach (var column in columns)
                {
                    var value = column.Select(row);
                    if (column.PerOwner && value is not null &&
                        (length <= scanLimit ? next.Contains(key, offset, value)
                            : !(seen ??= []).Add((key, column.Index, value))))
                        value = null;
                    next.Values[offset++] = value;
                }
            }
        }

        return next;
    }

    internal void Commit(TOwner owner, object? captured)
    {
        var next = (Contribution?)captured;
        started = true;
        if (owners.Remove(owner, out var prior))
            Apply(prior, delta: -1);
        if (next is null)
            return;
        owners.Add(owner, next);
        Apply(next, delta: 1);
    }

    void Apply(Contribution contribution, int delta)
    {
        int offset = 0;
        foreach (var key in contribution.Keys.AsSpan(0, contribution.Count))
        {
            if (!groups.TryGetValue(key, out var bucket))
            {
                ordered = null;
                groups.Add(key, bucket = new(key, countWidth));
            }
            bucket.Rows += delta;
            foreach (var column in columns)
            {
                var value = contribution.Values[offset++];
                if (value is null)
                    continue;
                int index = column.Index;
                if (column.Threshold > 0)
                {
                    // Only a crossing of the declared frequency changes the distinct count.
                    var member = (column.Index, value);
                    int previous = bucket.Frequencies.GetValueOrDefault(member);
                    int next = previous + delta;
                    if (next == 0)
                        bucket.Frequencies.Remove(member);
                    else
                        bucket.Frequencies[member] = next;
                    // Each add or removal crosses exactly one frequency, including demotions.
                    int crossed = Math.Max(previous, next);
                    if (column.Levels is { } levels)
                    {
                        if (!levels.TryGetValue(crossed, out var level))
                            continue;
                        index = level.Index;
                    }
                    else if (crossed != column.Threshold)
                        continue;
                }
                bucket.Counts[index] += delta;
            }
            if (bucket.Rows == 0)
            {
                ordered = null;
                groups.Remove(key);
            }
        }
    }

    Bucket[] Sort(IComparer<TKey>? order)
    {
        var entries = new Bucket[groups.Count];
        groups.Values.CopyTo(entries, 0);
        Array.Sort(entries, (left, right) => order is null
            ? GroupOrder<TKey>.CompareValues(left.Key.Value, right.Key.Value)
            : order.Compare(left.Key.Value, right.Key.Value));
        if (order is TypedGroupKey.StableOrder<TKey>)
        {
            cachedOrder = order;
            ordered = entries;
        }
        return entries;
    }

    /// <summary>
    /// Project one fresh result per nonempty group without scanning owners or distinct members.
    /// Order by key ascending, null last, ordinal for strings. Supply a comparer for other orders.
    /// </summary>
    public IReadOnlyList<TResult> Snapshot<TResult>(Func<TKey, Counts, TResult> project, IComparer<TKey>? order = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        Enter();
        try
        {
            var entries = ordered != null && ReferenceEquals(cachedOrder, order) ? ordered : Sort(order);
            // Reuse live buckets only. Every snapshot still owns its result array.
            var result = new TResult[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                var bucket = entries[i];
                result[i] = project(bucket.Key.Value, new(this, bucket.Rows, bucket.Counts));
            }
            return result;
        }
        finally
        {
            busy = false;
        }
    }

    void Enter()
    {
        if (busy)
            throw new InvalidOperationException("A selector cannot reenter this accumulator.");
        busy = true;
    }
}
