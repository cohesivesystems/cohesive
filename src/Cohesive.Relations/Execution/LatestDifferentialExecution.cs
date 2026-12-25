using System.Linq.Expressions;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Execution;

/// <summary>Compile a timed, owner-partitioned winner plan into one clock and incremental report branches.</summary>
public sealed class LatestDifferentialExecution<TOwner, TId, T, TItem> : IDifferentialReports
    where TOwner : notnull where TId : notnull where T : class where TItem : class
{
    readonly RankingOutputs<TOwner, T, TItem> rankings;
    readonly Func<T, TOwner> owner;
    readonly Func<T, TId> candidate;
    readonly CompiledWindow<T> interval;
    readonly LatestWindow<TOwner, TId, T> winners;
    readonly Dictionary<string, DifferentialExecution<TOwner, T, TItem>> reports = new(StringComparer.Ordinal);

    /// <summary>Check the serialized bindings and compile all selectors before use.</summary>
    public LatestDifferentialExecution(DifferentialPlan plan, long initialTick = 0)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!plan.ConsistentVersion() || plan.LatestBy is not { Key: FieldExpr id } order ||
            !Enum.IsDefined(order.Direction) || !Enum.IsDefined(order.NullPlacement) ||
            !DifferentialExpressions.Scalar(typeof(TId)))
            throw new ArgumentException("Expected a latest selection plan with a scalar candidate id.", nameof(plan));

        var schema = new DifferentialQuery<T, TItem>();
        interval = DifferentialExecution<TOwner, T, TItem>.Validate(plan, schema, out owner)
            ?? throw new ArgumentException("Winner selection requires a clock.", nameof(plan));
        var source = schema.Root.Binding;
        var row = Expression.Parameter(typeof(T));
        var field = DifferentialExpressions.Field(id, row, source);
        if (field.Type != typeof(TId))
            throw new ArgumentException("Candidate id type does not match the field.", nameof(plan));
        candidate = Expression.Lambda<Func<T, TId>>(field, row).Compile();
        IComparer<TId> ascending = typeof(TId) == typeof(string)
            ? (IComparer<TId>)(object)StringComparer.Ordinal : Comparer<TId>.Default;
        winners = new(order.Direction == QuerySortDirection.Ascending ? ascending :
            Comparer<TId>.Create((a, b) => ascending.Compare(b, a)), initialTick);

        rankings = new(plan);
        foreach (var group in plan.Groups)
        {
            ArgumentNullException.ThrowIfNull(group);
            var branch = new DifferentialExecution<TOwner, T, TItem>(plan, schema, owner, group, rankings);
            branch.Lifetime.CheckParent = winners.CheckRegistration;
            foreach (var report in group.Reports)
                if (!reports.TryAdd(report.Name, branch))
                    throw new ArgumentException("Duplicate report name " + report.Name, nameof(plan));

            var eligible = group.Eligible == null ? null : Expression.Lambda<Func<T, bool>>(
                DifferentialExpressions.Test(group.Eligible, row, source), row).Compile();
            winners.Select((key, winner) =>
            {
                if (winner == null) branch.Remove(key);
                else branch.Replace(winner);
            }, eligible);
        }
    }

    /// <summary>Read a declared cross-owner ranking by name and exact key type.</summary>
    public IRankedKeys<TOwner, TKey> Ranked<TKey>(string name) where TKey : notnull => rankings.Get<TKey>(name);

    /// <summary>Observe a report's selected parent replacements with the original interval start.
    /// Register before the first mutation. A removal supplies a null row and zero start.</summary>
    /// <remarks>Runs synchronously after eligibility, corrections and parent filtering, before
    /// child filtering or grouping. Treat rows as immutable and accept idempotent removals.
    /// Do not reenter the execution. Rebuild it and consumers if publication fails.
    /// Register again after opening a serialized plan.</remarks>
    public void ObserveSelected(string report, Action<TOwner, T?, long> replace)
    {
        ArgumentNullException.ThrowIfNull(replace);
        // Corrections preserve the base interval. Reuse the filtered branch, including
        // its null retractions, without a second selection or an owner-to-start index.
        SelectedRows(report).Observe((key, row) =>
            replace(key, row, row is null ? 0 : interval.Bounds(row).From));
    }

    /// <summary>Continue from a named report after winner selection and parent filtering.
    /// Register downstream operators before the first write. No second clock is created.</summary>
    public IncrementalRows<TOwner, T> SelectedRows(string report) => reports[report].SelectedRows;

    /// <summary>Continue from the selected parent and its filtered children before grouping
    /// or measure-specific filters. Register downstream operators before the first write.</summary>
    public IncrementalChildren<TOwner, T, TItem> SelectedItems(string report) => reports[report].SelectedItems;

    /// <summary>Register effective corrections before writing. The pure merge must preserve
    /// owner, candidate id and base bounds. Each layer is ranked independently.</summary>
    public EffectiveCorrections<TOwner, TId, TRevision, TEdit> Corrections<TRevision, TEdit>(
        IComparer<TRevision> tieBreak, Func<T, TEdit, T> merge, Func<TEdit, TEdit>? capture = null)
        where TRevision : notnull where TEdit : class
    {
        ArgumentNullException.ThrowIfNull(merge);
        return winners.Corrections<TRevision, TEdit>(tieBreak, (basis, edit) =>
        {
            var result = merge(basis, edit);
            if (result is null || !EqualityComparer<TOwner>.Default.Equals(owner(basis), owner(result))
                || !EqualityComparer<TId>.Default.Equals(candidate(basis), candidate(result))
                || interval.Bounds(basis) != interval.Bounds(result))
                throw new InvalidOperationException("Corrections must preserve owner, candidate id and base interval.");
            return result;
        }, capture);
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
