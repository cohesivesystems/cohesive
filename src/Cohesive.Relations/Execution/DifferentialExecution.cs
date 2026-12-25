using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Reflection;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using static Cohesive.Relations.Execution.DifferentialExpressions;

namespace Cohesive.Relations.Execution;

/// <summary>Bind named aggregate projections independently of source update policy.</summary>
public interface IDifferentialReports
{
    /// <summary>Bind ordered report columns to an exact positional constructor.</summary>
    IncrementalReport<TResult> Report<TResult>(string name);
}

/// <summary>Serial execution of a persisted owner-replacement plan. All reports are bound at open.</summary>
public sealed class DifferentialExecution<TOwner, T, TItem> : IDifferentialReports
    where TOwner : notnull where T : class where TItem : class
{
    readonly IncrementalRelation<TOwner, T> live;
    /// <summary>Read a declared cross-owner ranking by name and exact key type.</summary>
    public IRankedKeys<TOwner, TKey> Ranked<TKey>(string name) where TKey : notnull => rankings.Get<TKey>(name);

    internal IncrementalRows<TOwner, T> SelectedRows { get; private set; } = null!;
    internal IncrementalChildren<TOwner, T, TItem> SelectedItems { get; private set; } = null!;
    internal RelationLifetime Lifetime => live.Lifetime;
    readonly RankingOutputs<TOwner, T, TItem> rankings;
    readonly Dictionary<string, IOutput> outputs = new();

    /// <summary>Validate bindings and compile every branch before accepting any source changes.</summary>
    public DifferentialExecution(DifferentialPlan plan, long initialTick = 0)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var schema = new DifferentialQuery<T, TItem>();
        if (!plan.ConsistentVersion() || plan.LatestBy != null)
            throw Invalid("expected a plan without latest selection");
        var window = Validate(plan, schema, out var identity);
        rankings = new(plan);
        live = new(identity, window, initialTick);
        Bind(plan, schema, plan.Groups);
    }

    internal DifferentialExecution(DifferentialPlan plan, DifferentialQuery<T, TItem> schema,
        Func<T, TOwner> identity, DifferentialGroup group, RankingOutputs<TOwner, T, TItem> rankings)
    {
        this.rankings = rankings;
        // The shared winner index has already applied time and eligibility.
        live = new(identity, null, 0);
        Bind(plan, schema, [group]);
    }

    internal static CompiledWindow<T>? Validate(DifferentialPlan plan, DifferentialQuery<T, TItem> schema,
        out Func<T, TOwner> identity)
    {
        var source = schema.Root.Binding;
        var child = schema.Child;
        if (plan.Source is not { } root || plan.Expand is not { } expand
            || root.Shape != source.Shape || root.Binding != source.Id || root.Id != schema.Root.Node.Id
            || expand.ItemBinding != child.Id || expand.ItemShape != child.Shape || expand.ItemType != child.Type
            || string.IsNullOrWhiteSpace(expand.Id.Value) || expand.Input != (plan.Clock?.Filter?.Id ?? root.Id) || expand.Id == root.Id || expand.Id == expand.Input
            || plan.Groups.IsDefaultOrEmpty)
            throw Invalid("source, expansion or groups");
        CompiledWindow<T>? window = null;
        if (plan.Clock is { } clock)
        {
            if (clock.Filter is not { } filter || filter.Input != root.Id || filter.Id == root.Id
                || string.IsNullOrWhiteSpace(filter.Id.Value) || string.IsNullOrWhiteSpace(clock.Point?.Parameter))
                throw Invalid("clock");
            window = RelationWindowAuthoring.Compile(filter, source, clock.Point);
        }

        var row = Expression.Parameter(typeof(T));
        var owner = Field(plan.Owner, row, source);
        if (owner.Type != typeof(TOwner) || !Scalar(owner.Type))
            throw Invalid("owner");
        identity = Expression.Lambda<Func<T, TOwner>>(owner, row).Compile();
        return window;
    }

    void Bind(DifferentialPlan plan, DifferentialQuery<T, TItem> schema, ImmutableArray<DifferentialGroup> branches)
    {
        var source = schema.Root.Binding;
        var child = schema.Child;
        var expand = plan.Expand;
        var row = Expression.Parameter(typeof(T));
        var item = Expression.Parameter(typeof(TItem));
        var collection = Field(expand.Collection, row, source);
        if (!typeof(IReadOnlyList<TItem>).IsAssignableFrom(collection.Type))
            throw Invalid("item collection");
        var select = Expression.Lambda<Func<T, IReadOnlyList<TItem>>>(collection, row);
        foreach (var group in branches)
        {
            if (group == null || group.Keys.IsDefaultOrEmpty || group.Reports.IsDefaultOrEmpty)
                throw Invalid("empty group");
            var rows = live.Rows;
            if (group.ParentFilter != null)
                rows = rows.Where(Expression.Lambda<Func<T, bool>>(Test(group.ParentFilter, row, source), row));
            var items = rows.SelectMany(select);
            if (group.ItemFilter != null)
                items = items.Where(Expression.Lambda<Func<TItem, bool>>(Test(group.ItemFilter, item, child), item));

            // Only a single-group winner branch exposes its pre-aggregation stream.
            if (plan.LatestBy != null)
            {
                SelectedRows = rows;
                SelectedItems = items;
            }

            rankings.Bind(group, items, schema);
            var fields = group.Keys.Select(k =>
            {
                if (k?.Key is not FieldExpr f || !Enum.IsDefined(k.Direction) || !Enum.IsDefined(k.NullPlacement))
                    throw Invalid("key order");
                var field = f.Binding == source.Id ? Field(f, row, source) : Field(f, item, child);
                return Scalar(field.Type) ? field : throw Invalid("key type");
            }).ToArray();
            // Close the generic grouping once per branch. Reflection never runs during edits or reads.
            var key = TypedGroupKey.Create(fields);
            typeof(DifferentialExecution<TOwner, T, TItem>)
                .GetMethod(nameof(Register), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(key.Type)
                .Invoke(this, BindingFlags.DoNotWrapExceptions, null, [items, group, key, row, item, child], null);
        }
    }

    void Register<TKey>(IncrementalChildren<TOwner, T, TItem> items, DifferentialGroup group, Expression key,
        ParameterExpression row, ParameterExpression item, RelationQueryExpressionValueBinding<TItem> child)
    {
        var selector = Expression.Lambda<Func<T, TItem, TKey>>(key, row, item);
        var groups = items.GroupBy(selector, TypedGroupKey.Order<TKey>(group.Keys));
        var k = Expression.Parameter(typeof(TKey));
        var g = Expression.Parameter(typeof(GroupMeasures<TItem>));
        foreach (var report in group.Reports)
        {
            if (report == null || string.IsNullOrWhiteSpace(report.Name) || outputs.ContainsKey(report.Name)
                || report.Counts.IsDefaultOrEmpty || report.MinimumOwners.IsDefault)
                throw Invalid("missing or duplicate report");
            var levels = report.MinimumOwners.ToArray();
            outputs.Add(report.Name, groups.Prepare(g, levels, compiler =>
            {
                List<Expression> values = [.. TypedGroupKey.Columns(k, group.Keys.Length)];
                HashSet<string> names = [];
                foreach (var count in report.Counts)
                {
                    if (count == null || string.IsNullOrWhiteSpace(count.Name) || !names.Add(count.Name))
                        throw Invalid("missing or duplicate count");
                    values.Add(compiler.Visit(Measure(count, g, item, child)));
                }
                return new Output<TKey>(groups, k, values.ToArray(), compiler, levels);
            }));
        }
    }

    interface IOutput
    {
        IncrementalReport<TResult> Bind<TResult>();
    }

    sealed class Output<TKey>(IncrementalGrouping<TOwner, TItem, TKey> groups, ParameterExpression key,
        Expression[] columns, IncrementalGrouping<TOwner, TItem, TKey>.ReductionCompiler compiler, int[] levels) : IOutput
    {
        public IncrementalReport<TResult> Bind<TResult>()
        {
            var ctor = typeof(TResult).GetConstructor(BindingFlags.Public | BindingFlags.Instance | BindingFlags.ExactBinding,
                null, columns.Select(c => c.Type).ToArray(), null) ?? throw Invalid("output constructor for " + typeof(TResult));
            return groups.Bind<TResult>(key, Expression.New(ctor, columns), compiler, levels);
        }
    }

    /// <summary>Capture replacement contributions for every branch.</summary>
    public void Replace(T row) => live.Replace(row);

    /// <summary>Retract a current or scheduled owner.</summary>
    public void Remove(TOwner id) => live.Remove(id);

    /// <summary>Advance the logical clock on a timed plan.</summary>
    public void AdvanceTo(long tick) => live.AdvanceTo(tick);

    /// <summary>Bind the ordered output columns to an exact positional constructor.</summary>
    public IncrementalReport<TResult> Report<TResult>(string name) => outputs[name].Bind<TResult>();

    static Expression Measure(DifferentialCount count, ParameterExpression group, ParameterExpression item,
        RelationQueryExpressionValueBinding<TItem> binding)
    {
        var filter = count.Filter == null ? null : Test(count.Filter, item, binding);
        if (count.Domain == CountDomain.Rows && count.Value == null)
            return filter == null ? Expression.Call(group, nameof(GroupMeasures<TItem>.Count), null)
                : Expression.Call(group, nameof(GroupMeasures<TItem>.CountWhere), null,
                    Expression.Lambda<Func<TItem, bool>>(filter, item));
        if (count.Domain == CountDomain.Owners && count.Value == null && filter == null)
            return Expression.Call(group, nameof(GroupMeasures<TItem>.CountOwners), null);
        if (count.Domain is not (CountDomain.Shared or CountDomain.Distinct) || count.Value == null)
            throw Invalid("count domain or selector");
        var field = Field(count.Value, item, binding);
        if (!Scalar(field.Type)) throw Invalid("distinct value");
        var value = Box(field);
        if (filter != null) value = Expression.Condition(filter, value, Expression.Constant(null));
        var method = count.Domain == CountDomain.Shared
            ? nameof(GroupMeasures<TItem>.CountShared) : nameof(GroupMeasures<TItem>.CountDistinct);
        return Expression.Call(group, method, null, Expression.Lambda<Func<TItem, object?>>(value, item));
    }

    static Expression Box(Expression value) => Expression.Convert(value, typeof(object));
}

// Authoring and execution must accept the same predicate domain.
internal static class DifferentialExpressions
{
    internal static Expression Test(Expr expr, ParameterExpression row, RelationQueryExpressionValueBinding binding)
    {
        if (expr is FieldExpr flag && Field(flag, row, binding) is { Type: var type } boolean && type == typeof(bool))
            return boolean;
        if (expr is UnaryExpr(UnaryOperator.Not, var operand))
            return Expression.Not(Test(operand, row, binding));
        if (expr is BinaryExpr(BinaryOperator.And, var left, var right))
            return Expression.AndAlso(Test(left, row, binding), Test(right, row, binding));
        if (expr is BinaryExpr(BinaryOperator.Eq, FieldExpr field, ConstantExpr { Value.Kind: ObservationValueKind.Null }))
        {
            var member = Field(field, row, binding);
            if (!member.Type.IsValueType)
                return Expression.ReferenceEqual(member, Expression.Constant(null, member.Type));
            if (Nullable.GetUnderlyingType(member.Type) != null)
                return Expression.Not(Expression.Property(member, "HasValue"));
            throw Invalid("null comparison");
        }
        if (expr is BinaryExpr(BinaryOperator.Eq, var lhs, var rhs))
        {
            // Literals are operands here, not standalone eligibility policies.
            Expression BooleanOperand(Expr value) =>
                value is ConstantExpr { Value.Kind: ObservationValueKind.Bool } literal
                    ? Expression.Constant(literal.Value.Bool)
                    : Test(value, row, binding);

            return Expression.Equal(BooleanOperand(lhs), BooleanOperand(rhs));
        }
        if (expr is BinaryExpr(BinaryOperator.Ge, AggregateExpr { Operator: AggregateOperator.Count,
                GroupBy.Length: 0, ReturnType: ScalarTypeRef result } count, ConstantExpr minimum)
            && result == new ScalarTypeRef(ScalarTypeKind.Int64) && minimum.Value.TryGetInt32(out int n))
        {
            var list = Field(count.Source, row, binding);
            var collection = list.Type.GetInterfaces().Append(list.Type).SingleOrDefault(t =>
                t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IReadOnlyCollection<>));
            if (collection == null) throw Invalid("collection cardinality");
            return Expression.GreaterThanOrEqual(Expression.Property(Expression.Convert(list, collection), "Count"),
                Expression.Constant(n));
        }
        throw new NotSupportedException("Unsupported differential predicate " + expr.GetType().Name);
    }

    internal static Expression Field(Expr expr, ParameterExpression row, RelationQueryExpressionValueBinding binding)
    {
        if (expr is not FieldExpr field || field.Binding != binding.Id || field.Path.Segments.IsDefaultOrEmpty)
            throw Invalid("unbound field");
        Expression value = row;
        List<PropertyInfo> path = [];
        // Resolve through the shape mapping so renamed properties survive serialization.
        for (int i = 1; i <= field.Path.Segments.Length; i++)
        {
            var prefix = new FieldPath(field.Path.Segments.Take(i).ToImmutableArray());
            var member = value.Type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(p => p.GetMethod is { IsPublic: true } && p.GetIndexParameters().Length == 0)
                .SingleOrDefault(p => binding.MemberPathResolver!(row.Type, [.. path, p]) == prefix);
            if (member == null) throw Invalid("unknown field " + field.Path);
            path.Add(member);
            value = Expression.Property(value, member);
        }
        return value;
    }

    internal static bool Scalar(Type t) => t == typeof(string) || t == typeof(int) || t == typeof(long)
        || t == typeof(bool) || t == typeof(Guid);

    internal static ArgumentException Invalid(string reason) => new("Invalid differential plan — " + reason);
}
