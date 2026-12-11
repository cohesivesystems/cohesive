using Cohesive.Relations.Execution;
using Cohesive.Relations.Diagnostics;

namespace Cohesive.Relations.Authoring;

/// <summary>Owned nested DTOs and a single detailed evaluation over the same admitted inputs.</summary>
/// <typeparam name="TResult">Declared nested result type.</typeparam>
public sealed class RootedMappingResult<TResult> where TResult : class
{
    readonly Lazy<Task<RelationQueryEvaluationOutcome>> detailed;

    internal RootedMappingResult(TResult[] rows, RelationQueryEvaluationId evaluation,
        Func<Task<RelationQueryEvaluationOutcome>> evaluate)
    {
        Rows = rows;
        Evaluation = evaluation;
        IsSuccessful = true;
        UsedDirectMapping = true;
        detailed = new(evaluate);
    }

    internal RootedMappingResult(TResult[] rows, RelationQueryEvaluationOutcome outcome)
    {
        Rows = rows;
        Evaluation = outcome.Evaluation.Evaluation;
        IsSuccessful = outcome.IsSuccessful;
        detailed = new(() => Task.FromResult(outcome));
    }

    /// <summary>Nested DTOs in the requested presentation order (canonical by default), empty on unsuccessful evaluation.</summary>
    public IReadOnlyList<TResult> Rows { get; }

    /// <summary>Identity assigned when the snapshot was mapped.</summary>
    public RelationQueryEvaluationId Evaluation { get; }

    /// <summary>Whether mapping completed successfully, including a successful empty result.</summary>
    public bool IsSuccessful { get; }

    /// <summary>Whether detailed evaluation was deferred by the compiled mapping path.</summary>
    public bool UsedDirectMapping { get; }

    /// <summary>Gets the canonical outcome. Concurrent callers share one execution, including any exception.</summary>
    /// <returns>The outcome over the original frozen inputs, policy and evaluation identity.</returns>
    public Task<RelationQueryEvaluationOutcome> GetEvaluationAsync() => detailed.Value;
}
