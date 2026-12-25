using System.Linq.Expressions;
using Cohesive.Relations.IR;
using Cohesive.Relations.Execution;

namespace Cohesive.Relations.Authoring;

/// <summary>Reusable report algebra over an unclocked row and its expanded items.</summary>
public sealed class DifferentialFragment<T, TItem> where T : class where TItem : class
{
    internal DifferentialFragment(DifferentialPlan plan) => Plan = plan;

    /// <summary>Execute directly on the original row type or embed in another query.</summary>
    public DifferentialPlan Plan { get; }
}

public sealed partial class DifferentialQuery<T, TItem>
{
    /// <summary>Declare owner identity, expansion and reductions once, without a source policy.</summary>
    public DifferentialFragment<T, TItem> Fragment<TOwner>(Expression<Func<T, TOwner>> owner,
        Expression<Func<T, IReadOnlyList<TItem>>> items, DifferentialGroup[] groups) where TOwner : notnull
    {
        ArgumentNullException.ThrowIfNull(groups);
        HashSet<string> names = new(StringComparer.Ordinal);
        if (groups.Length == 0)
            throw new ArgumentException("A fragment requires a group.", nameof(groups));
        foreach (var group in groups)
        {
            if (group is null || group.Keys.IsDefaultOrEmpty || group.Reports.IsDefaultOrEmpty)
                throw new ArgumentException("Each group requires keys and reports.", nameof(groups));
            if (group.Eligible != null)
                throw new ArgumentException("Supply winner eligibility when binding the fragment.", nameof(groups));
            foreach (var report in group.Reports)
            {
                if (string.IsNullOrWhiteSpace(report?.Name))
                    throw new ArgumentException("A report name is required.", nameof(groups));
                if (!names.Add(report.Name))
                    throw new ArgumentException("Duplicate report name " + report.Name, nameof(groups));
            }
        }
        return new(Define(owner, items, groups));
    }

    /// <summary>Apply a report fragment to a nested row with optional clock membership.</summary>
    public DifferentialPlan Define<TRow>(DifferentialFragment<TRow, TItem> fragment,
        Expression<Func<T, TRow>> row, Func<RelationClock, Expression<Func<T, bool>>>? membership = null)
        where TRow : class => Embed(fragment, row, membership, null, null);

    /// <summary>Choose the latest eligible source row independently for each named report.
    /// Reports omitted from eligible accept every active candidate.</summary>
    public DifferentialPlan DefineLatest<TRow, TId>(DifferentialFragment<TRow, TItem> fragment,
        Expression<Func<T, TRow>> row, Expression<Func<T, TId>> candidate,
        Func<RelationClock, Expression<Func<T, bool>>> membership,
        IReadOnlyDictionary<string, Expression<Func<T, bool>>>? eligible,
        QuerySortDirection tieBreak) where TRow : class where TId : notnull
        => DefineLatest(fragment, row, candidate, membership, eligible, tieBreak, null);

    /// <summary>Apply eligible before ranking, then afterSelection to the winning outer row.
    /// A rejected winner contributes nothing and never reveals a runner-up.</summary>
    public DifferentialPlan DefineLatest<TRow, TId>(DifferentialFragment<TRow, TItem> fragment,
        Expression<Func<T, TRow>> row, Expression<Func<T, TId>> candidate,
        Func<RelationClock, Expression<Func<T, bool>>> membership,
        IReadOnlyDictionary<string, Expression<Func<T, bool>>>? eligible = null,
        QuerySortDirection tieBreak = QuerySortDirection.Ascending,
        IReadOnlyDictionary<string, Expression<Func<T, bool>>>? afterSelection = null) where TRow : class where TId : notnull
    {
        ArgumentNullException.ThrowIfNull(membership);
        return Embed(fragment, row, membership, eligible, afterSelection) with
        {
            Version = 2,
            LatestBy = new QueryOrdering(Row(candidate), tieBreak)
        };
    }

    DifferentialPlan Embed<TRow>(DifferentialFragment<TRow, TItem> fragment, Expression<Func<T, TRow>> row,
        Func<RelationClock, Expression<Func<T, bool>>>? membership, IReadOnlyDictionary<string, Expression<Func<T, bool>>>? eligible,
        IReadOnlyDictionary<string, Expression<Func<T, bool>>>? afterSelection)
        where TRow : class
    {
        ArgumentNullException.ThrowIfNull(fragment);
        var plan = fragment.Plan;
        var prefix = Row(row);
        var policies = Lower(eligible, nameof(eligible));
        var visibility = Lower(afterSelection, nameof(afterSelection));

        Dictionary<string, Expr> Lower(IReadOnlyDictionary<string, Expression<Func<T, bool>>>? selectors, string parameter)
        {
            var predicates = new Dictionary<string, Expr>(StringComparer.Ordinal);
            if (selectors is null) return predicates;
            var source = Expression.Parameter(typeof(T));
            foreach (var (name, predicate) in selectors)
            {
                if (predicate is null)
                    throw new ArgumentException("Null predicate for " + name, parameter);
                try
                {
                    // Binding ids are local to each query. Lower only selectors rooted in this source.
                    var test = query.ExpressionLowerer.LowerValue(predicate, [Root.Binding],
                        "differential/" + parameter).RequireValue().Value;
                    _ = DifferentialExpressions.Test(test, source, Root.Binding);
                    predicates.Add(name, test);
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException)
                {
                    throw new ArgumentException($"Invalid predicate for report '{name}': {error.Message}", parameter, error);
                }
            }
            return predicates;
        }

        FieldExpr Bind(FieldExpr field)
        {
            if (field.Binding == plan.Expand.ItemBinding)
                return field with { Binding = Child.Id };
            if (field.Binding != plan.Source.Binding)
                throw new ArgumentException("Unbound fragment field " + field.Path);
            return new(new FieldPath([.. prefix.Path.Segments, .. field.Path.Segments]), prefix.Binding);
        }

        // Only rewrite the expression domain supported by differential execution.
        Expr Rewrite(Expr expr) => expr switch
        {
            FieldExpr f => Bind(f),
            ConstantExpr => expr,
            UnaryExpr u => u with { Operand = Rewrite(u.Operand) },
            BinaryExpr b => b with { Left = Rewrite(b.Left), Right = Rewrite(b.Right) },
            AggregateExpr a when a.GroupBy.IsEmpty => a with { Source = Rewrite(a.Source) },
            _ => throw new NotSupportedException("Unsupported fragment expression " + expr.GetType().Name)
        };
        Expr? Filter(Expr? expr) => expr == null ? null : Rewrite(expr);
        DifferentialCount Count(DifferentialCount count) => count with
        {
            Value = count.Value == null ? null : Bind(count.Value),
            Filter = Filter(count.Filter)
        };

        List<DifferentialGroup> branches = [];
        foreach (var group in plan.Groups)
        {
            var bound = group with
            {
                Keys = [.. group.Keys.Select(k => k with { Key = Rewrite(k.Key) })],
                ParentFilter = Filter(group.ParentFilter),
                ItemFilter = Filter(group.ItemFilter),
                Reports = [.. group.Reports.Select(r => r with { Counts = [.. r.Counts.Select(Count)] })]
            };
            // Both predicates refer to the outer row. Only the fragment fields receive the prefix.
            foreach (var partition in bound.Reports.GroupBy(r =>
                (Before: policies.GetValueOrDefault(r.Name), After: visibility.GetValueOrDefault(r.Name))))
            {
                var after = partition.Key.After;
                branches.Add(bound with
                {
                    Eligible = partition.Key.Before,
                    ParentFilter = after == null ? bound.ParentFilter :
                        bound.ParentFilter == null ? after : Expr.And(after, bound.ParentFilter),
                    Reports = [.. partition]
                });
            }
            foreach (var report in bound.Reports)
            {
                policies.Remove(report.Name);
                visibility.Remove(report.Name);
            }
        }
        if (visibility.Count != 0)
            throw new ArgumentException("Unknown report " + visibility.Keys.First(), nameof(afterSelection));
        if (policies.Count != 0)
            throw new ArgumentException("Unknown report " + policies.Keys.First(), nameof(eligible));
        return Build(Bind(plan.Owner), Bind((FieldExpr)plan.Expand.Collection), [.. branches], membership);
    }
}
