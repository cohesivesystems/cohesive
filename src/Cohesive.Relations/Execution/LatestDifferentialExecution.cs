using System.Linq.Expressions;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Execution;

/// <summary>Compile a timed, owner-partitioned winner plan into one clock and incremental report branches.</summary>
public sealed class LatestDifferentialExecution<TOwner, TId, T, TItem> : IDifferentialReports
    where TOwner : notnull where TId : notnull where T : class where TItem : class
{
    readonly Func<T, TOwner> owner;
    readonly Func<T, TId> candidate;
    readonly CompiledWindow<T> interval;
    readonly LatestWindow<TOwner, TId, T> winners;
    readonly Dictionary<string, DifferentialExecution<TOwner, T, TItem>> reports = new(StringComparer.Ordinal);

    /// <summary>Check the serialized bindings and compile all selectors before use.</summary>
    public LatestDifferentialExecution(DifferentialPlan plan, long initialTick = 0)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Version != 2 || plan.LatestBy is not { Key: FieldExpr id } order ||
            !Enum.IsDefined(order.Direction) || !Enum.IsDefined(order.NullPlacement) ||
            !DifferentialExecution<TOwner, T, TItem>.Scalar(typeof(TId)))
            throw new ArgumentException("Expected a version 2 plan with a scalar candidate id.", nameof(plan));

        var schema = new DifferentialQuery<T, TItem>();
        interval = DifferentialExecution<TOwner, T, TItem>.Validate(plan, schema, out owner)
            ?? throw new ArgumentException("Winner selection requires a clock.", nameof(plan));
        var source = schema.Root.Binding;
        var row = Expression.Parameter(typeof(T));
        var field = DifferentialExecution<TOwner, T, TItem>.Field(id, row, source);
        if (field.Type != typeof(TId))
            throw new ArgumentException("Candidate id type does not match the field.", nameof(plan));
        candidate = Expression.Lambda<Func<T, TId>>(field, row).Compile();
        IComparer<TId> ascending = typeof(TId) == typeof(string)
            ? (IComparer<TId>)(object)StringComparer.Ordinal : Comparer<TId>.Default;
        winners = new(order.Direction == QuerySortDirection.Ascending ? ascending :
            Comparer<TId>.Create((a, b) => ascending.Compare(b, a)), initialTick);

        foreach (var group in plan.Groups)
        {
            ArgumentNullException.ThrowIfNull(group);
            var branch = new DifferentialExecution<TOwner, T, TItem>(plan, schema, owner, group);
            foreach (var report in group.Reports)
                if (!reports.TryAdd(report.Name, branch))
                    throw new ArgumentException("Duplicate report name " + report.Name, nameof(plan));

            var eligible = group.Eligible == null ? null : Expression.Lambda<Func<T, bool>>(
                DifferentialExecution<TOwner, T, TItem>.Test(group.Eligible, row, source), row).Compile();
            winners.Select((key, winner) =>
            {
                if (winner == null) branch.Remove(key);
                else branch.Replace(winner);
            }, eligible);
        }
    }

    /// <summary>Capture a replacement for the row's owner and candidate id.</summary>
    public void Replace(T row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var (from, until) = interval.Bounds(row);
        winners.Replace(owner(row), candidate(row), row, from, until);
    }

    /// <summary>Remove a single candidate and reveal any eligible predecessor.</summary>
    public void Remove(TOwner key, TId id) => winners.Replace(key, id, null, 0, 0);

    /// <summary>Advance all branches together using only due boundaries.</summary>
    public void AdvanceTo(long tick) => winners.AdvanceTo(tick);

    /// <summary>Bind a report's ordered keys and counts to its positional result type.</summary>
    public IncrementalReport<TResult> Report<TResult>(string name) => reports[name].Report<TResult>(name);
}
