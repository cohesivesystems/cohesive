using System.Linq.Expressions;

namespace Cohesive.Relations.Execution;

/// <summary>Symbolic reductions available inside an incremental group projection.</summary>
public sealed class GroupMeasures<T>
{
    internal GroupMeasures() { }

    /// <summary>Rows including duplicates.</summary>
    public int Count() => throw Marker();

    /// <summary>Count matching rows without filtering the group.</summary>
    public int CountWhere(Func<T, bool> predicate) => throw Marker();

    /// <summary>Distinct owners contributing at least one row.</summary>
    public int CountOwners() => throw Marker();

    /// <summary>Distinct non-null values.</summary>
    public int CountDistinct(Func<T, object?> select) => throw Marker();

    /// <summary>Non-null values appearing under at least the requested number of distinct owners.</summary>
    public int CountShared(Func<T, object?> select) => throw Marker();

    static InvalidOperationException Marker() => new("Group measures are valid only in a projection.");
}

/// <summary>One maintained grouping, shared by all its projections.</summary>
public sealed class IncrementalGrouping<TOwner, T, TKey> where TOwner : notnull
{
    readonly RelationLifetime lifetime;
    readonly IncrementalGroups<TOwner, T, TKey> groups;
    readonly IComparer<TKey>? order;

    internal IncrementalGrouping(RelationLifetime lifetime, IncrementalGroups<TOwner, T, TKey> groups,
        IComparer<TKey>? order) => (this.lifetime, this.groups, this.order) = (lifetime, groups, order);

    /// <summary>Derive counters from a projection. Supply all supported owner minima for CountShared.</summary>
    public IncrementalReport<TResult> Select<TResult>(
        Expression<Func<TKey, GroupMeasures<T>, TResult>> projection, params int[] minimumOwners)
    {
        lifetime.Configuring();
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentNullException.ThrowIfNull(minimumOwners);
        var levels = minimumOwners.ToArray();
        return Prepare(projection.Parameters[1], levels, compiler =>
            Bind<TResult>(projection.Parameters[0], compiler.Visit(projection.Body), compiler, levels));
    }

    // Register all counters before the first edit, even when the consumer chooses a
    // result constructor later. Failed declarations roll back as one configuration.
    internal TResult Prepare<TResult>(ParameterExpression group, int[] levels, Func<ReductionCompiler, TResult> build)
    {
        lifetime.Configuring();
        var compiler = new ReductionCompiler(groups, group, levels);
        return groups.Configure(() =>
        {
            var result = build(compiler);
            if (levels.Length > 0 && !compiler.Shared)
                throw new ArgumentException("Owner thresholds require CountShared.", "minimumOwners");
            return result;
        });
    }

    internal IncrementalReport<TResult> Bind<TResult>(ParameterExpression key, Expression body,
        ReductionCompiler compiler, int[] levels)
    {
        var project = Expression.Lambda<Func<TKey, int, int[], int, TResult>>(body,
            key, compiler.Rows, compiler.Values, compiler.Minimum).Compile();
        return new(minimum =>
        {
            using var read = lifetime.Read();
            if (levels.Length == 0 ? minimum != null : minimum == null || !levels.Contains(minimum.Value))
                throw new ArgumentOutOfRangeException(nameof(minimum), "Select a declared owner threshold.");
            return groups.Snapshot((key, counts) => project(key, counts.Count, counts.Values, minimum ?? 0), order);
        });
    }

    // Replace symbolic reductions with reads from the maintained count vector. No input
    // rows, grouping enumeration or distinct-value scans are needed at snapshot time.
    internal sealed class ReductionCompiler(IncrementalGroups<TOwner, T, TKey> groups, ParameterExpression group,
        int[] levels) : ExpressionVisitor
    {
        internal bool Shared { get; private set; }
        internal readonly ParameterExpression Rows = Expression.Parameter(typeof(int), "rows");
        internal readonly ParameterExpression Values = Expression.Parameter(typeof(int[]), "counts");
        internal readonly ParameterExpression Minimum = Expression.Parameter(typeof(int), "minimum");

        protected override Expression VisitParameter(ParameterExpression node) => node == group
            ? throw new NotSupportedException("Use the group only through its count operations.")
            : base.VisitParameter(node);

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Object != group)
                return base.VisitMethodCall(node);
            if (node.Method.Name == nameof(GroupMeasures<T>.Count))
                return Rows;
            if (node.Method.Name == nameof(GroupMeasures<T>.CountShared))
            {
                Shared = true;
                var thresholds = groups.Values(Selector<object?>(node)).CountByMinimumOwners(levels);
                Func<int, int> index = level => thresholds[level].Index;
                return Expression.ArrayIndex(Values, Expression.Invoke(Expression.Constant(index), Minimum));
            }
            var measure = node.Method.Name switch
            {
                nameof(GroupMeasures<T>.CountWhere) => groups.CountWhere(Selector<bool>(node)),
                nameof(GroupMeasures<T>.CountOwners) => groups.CountOwners(),
                nameof(GroupMeasures<T>.CountDistinct) => groups.CountDistinct(Selector<object?>(node)),
                _ => throw new NotSupportedException(node.Method.Name)
            };
            return Expression.ArrayIndex(Values, Expression.Constant(measure.Index));
        }

        static Func<T, TValue> Selector<TValue>(MethodCallExpression node) =>
            node.Arguments[0] is Expression<Func<T, TValue>> selector
                ? selector.Compile()
                : throw new NotSupportedException("Specify an inline row selector for " + node.Method.Name);
    }
}

/// <summary>Read a fresh result from maintained groups without scanning source rows.</summary>
public sealed class IncrementalReport<TResult>
{
    readonly Func<int?, IReadOnlyList<TResult>> read;
    internal IncrementalReport(Func<int?, IReadOnlyList<TResult>> read) => this.read = read;

    /// <summary>Supply an owner minimum only for a parameterized projection.</summary>
    public IReadOnlyList<TResult> Snapshot(int? minimumOwners = null) => read(minimumOwners);
}
