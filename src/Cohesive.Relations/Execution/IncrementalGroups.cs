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

        /// <summary>Replace one owner's rows and context. Null or empty rows remove its old contributions.</summary>
        public void Replace(TOwner owner, TContext context, IReadOnlyList<TRow>? rows)
            => groups.ReplaceCore(owner, rows, context, select);

        /// <summary>Project live groups in the specified order without scanning owners.</summary>
        public IReadOnlyList<TResult> Snapshot<TResult>(Func<TKey, Counts, TResult> project, IComparer<TKey>? order = null)
            => groups.Snapshot(project, order);
    }

    readonly Dictionary<TOwner, Contribution> owners = [];
    readonly Dictionary<Key, Bucket> groups = [];
    readonly List<Measure> measures = [];
    bool started;
    bool busy;

    // Wrap nullable keys so null never needs a sentinel in the user's value domain.
    readonly record struct Key(TKey Value);
    sealed class Contribution(int capacity, int columns)
    {
        public readonly Key[] Keys = new Key[capacity];
        public readonly object?[] Values = new object?[checked(capacity * columns)];
        public int Count;
    }

    sealed class Bucket(int width)
    {
        public int Rows;
        public readonly int[] Counts = new int[width];
        public readonly Dictionary<(int Column, object Value), int> Frequencies = [];
    }

    /// <summary>A count declared on a particular accumulator before its first replacement.</summary>
    public sealed class Measure
    {
        internal Measure(IncrementalGroups<TOwner, TRow, TKey> owner, int index, Func<TRow, object?> select, int threshold, bool perOwner)
            => (Owner, Index, Select, Threshold, PerOwner) = (owner, index, select, threshold, perOwner);

        internal IncrementalGroups<TOwner, TRow, TKey> Owner { get; }
        internal int Index { get; }
        internal Func<TRow, object?> Select { get; }
        // Zero counts contributions directly. Positive thresholds track a frequency per value.
        internal int Threshold { get; }
        internal bool PerOwner { get; }
    }

    /// <summary>Read counts only during the snapshot projection.</summary>
    public readonly ref struct Counts
    {
        readonly IncrementalGroups<TOwner, TRow, TKey> owner;
        readonly ReadOnlySpan<int> values;

        internal Counts(IncrementalGroups<TOwner, TRow, TKey> owner, int rows, int[] values)
        {
            this.owner = owner;
            Count = rows;
            this.values = values;
        }

        /// <summary>Number of rows, including duplicates.</summary>
        public int Count { get; }

        /// <summary>Get a declared count. A measure from another instance is invalid.</summary>
        public int this[Measure measure] => measure.Owner == owner
            ? values[measure.Index]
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

    Measure Declare(Func<TRow, object?> select, int threshold = 0, bool perOwner = false)
    {
        if (started || busy)
            throw new InvalidOperationException("Declare counts before replacing rows.");
        var measure = new Measure(this, measures.Count, select, threshold, perOwner);
        measures.Add(measure);
        return measure;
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
            // Capture before retracting. An input buffer may be reused immediately after this call.
            int length = rows?.Count ?? 0;
            Contribution? next = null;
            if (length > 0)
            {
                // One Replace covers one owner. Capture only the first occurrence so retraction
                // applies the identical membership delta without a second per-owner index.
                HashSet<(Key Group, int Column, object Value)>? seen = null;
                int offset = 0;
                for (int i = 0; i < length; i++)
                {
                    var row = rows![i];
                    if (include is not null && !include(row))
                        continue;
                    // Allocate on the first match. Keep a dense prefix without re-evaluating the predicate.
                    next ??= new(length - i, measures.Count);
                    var key = new Key(groupBy(context, row));
                    next.Keys[next.Count++] = key;
                    foreach (var measure in measures)
                    {
                        var value = measure.Select(row);
                        if (measure.PerOwner && value is not null &&
                            !(seen ??= []).Add((key, measure.Index, value)))
                            value = null;
                        next.Values[offset++] = value;
                    }
                }
            }

            started = true;
            if (owners.Remove(owner, out var prior))
                Apply(prior, delta: -1);
            if (next is null)
                return;
            owners.Add(owner, next);
            Apply(next, delta: 1);
        }
        finally
        {
            busy = false;
        }
    }

    void Apply(Contribution contribution, int delta)
    {
        int offset = 0;
        foreach (var key in contribution.Keys.AsSpan(0, contribution.Count))
        {
            if (!groups.TryGetValue(key, out var bucket))
                groups.Add(key, bucket = new(measures.Count));
            bucket.Rows += delta;
            foreach (var measure in measures)
            {
                var value = contribution.Values[offset++];
                if (value is null)
                    continue;
                if (measure.Threshold > 0)
                {
                    // Only a crossing of the declared frequency changes the distinct count.
                    var member = (measure.Index, value);
                    int previous = bucket.Frequencies.GetValueOrDefault(member);
                    int next = previous + delta;
                    if (next == 0)
                        bucket.Frequencies.Remove(member);
                    else
                        bucket.Frequencies[member] = next;
                    if ((previous >= measure.Threshold) == (next >= measure.Threshold))
                        continue;
                }
                bucket.Counts[measure.Index] += delta;
            }
            if (bucket.Rows == 0)
                groups.Remove(key);
        }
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
            var keys = new Key[groups.Count];
            groups.Keys.CopyTo(keys, 0);
            Array.Sort(keys, (left, right) => order is null
                ? GroupOrder<TKey>.CompareValues(left.Value, right.Value) : order.Compare(left.Value, right.Value));
            var result = new TResult[keys.Length];
            for (int i = 0; i < keys.Length; i++)
            {
                var key = keys[i];
                var bucket = groups[key];
                result[i] = project(key.Value, new(this, bucket.Rows, bucket.Counts));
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
