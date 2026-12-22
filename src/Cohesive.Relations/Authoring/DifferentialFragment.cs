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
        where TRow : class => Embed(fragment, row, membership, null);

    /// <summary>Choose the latest eligible source row independently for each named report.
    /// Reports omitted from eligible accept every active candidate.</summary>
    public DifferentialPlan DefineLatest<TRow, TId>(DifferentialFragment<TRow, TItem> fragment,
        Expression<Func<T, TRow>> row, Expression<Func<T, TId>> candidate,
        Func<RelationClock, Expression<Func<T, bool>>> membership,
        IReadOnlyDictionary<string, Expression<Func<T, bool>>>? eligible = null,
        QuerySortDirection tieBreak = QuerySortDirection.Ascending) where TRow : class where TId : notnull
    {
        ArgumentNullException.ThrowIfNull(membership);
        return Embed(fragment, row, membership, eligible) with
        {
            Version = 2,
            LatestBy = new QueryOrdering(Row(candidate), tieBreak)
        };
    }

    DifferentialPlan Embed<TRow>(DifferentialFragment<TRow, TItem> fragment, Expression<Func<T, TRow>> row,
        Func<RelationClock, Expression<Func<T, bool>>>? membership, IReadOnlyDictionary<string, Expression<Func<T, bool>>>? eligible)
        where TRow : class
    {
        ArgumentNullException.ThrowIfNull(fragment);
        var plan = fragment.Plan;
        var prefix = Row(row);
        var policies = new Dictionary<string, Expr>(StringComparer.Ordinal);
        if (eligible != null)
        {
            var source = Expression.Parameter(typeof(T));
            foreach (var (name, predicate) in eligible)
            {
                if (predicate is null)
                    throw new ArgumentException("Null eligibility for " + name, nameof(eligible));
                try
                {
                    // Binding ids are local to each query. Lower only selectors rooted in this source.
                    var test = query.ExpressionLowerer.LowerValue(predicate, [Root.Binding],
                        "differential/eligibility").RequireValue().Value;
                    _ = DifferentialExpressions.Test(test, source, Root.Binding);
                    policies.Add(name, test);
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException)
                {
                    throw new ArgumentException($"Invalid eligibility for report '{name}': {error.Message}",
                        nameof(eligible), error);
                }
            }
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
            // A shared grouping must split when reports choose different winning rows.
            // Eligibility belongs to the outer source and must never receive the inner prefix.
            foreach (var partition in bound.Reports.GroupBy(r => policies.GetValueOrDefault(r.Name)))
                branches.Add(bound with { Eligible = partition.Key, Reports = [.. partition] });
            foreach (var report in bound.Reports) policies.Remove(report.Name);
        }
        if (policies.Count != 0)
            throw new ArgumentException("Unknown report " + policies.Keys.First(), nameof(eligible));
        return Build(Bind(plan.Owner), Bind((FieldExpr)plan.Expand.Collection), [.. branches], membership);
    }
}
