using Cohesive.Relations.Execution;

namespace Cohesive.Api.Execution.Services;

/// <summary>Complete-result budgets for a service collection. Overflow fails the read without truncation.</summary>
public sealed record ServiceQueryLimits
{
    /// <summary>Use the relation evaluator's root-row allowance and 16 MiB of decoded scalar values.</summary>
    public static ServiceQueryLimits Default { get; } = new((int)RelationQueryEvaluator.DefaultMaximumRootRows, 16 * 1024 * 1024);

    /// <summary>Opt into the largest supported result, reserving one extra row for overflow detection.
    /// Only use this when the application independently controls the size of the collection.</summary>
    public static ServiceQueryLimits Maximum { get; } = new(int.MaxValue - 1, long.MaxValue);

    /// <summary>Set positive budgets for the complete array, including hidden presence fields.</summary>
    public ServiceQueryLimits(int maximumRows, long maximumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);
        ArgumentOutOfRangeException.ThrowIfEqual(maximumRows, int.MaxValue);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        MaximumRows = maximumRows;
        MaximumBytes = maximumBytes;
    }

    /// <summary>Maximum number of rows returned by a single read.</summary>
    public int MaximumRows { get; }

    /// <summary>Maximum bytes of decoded scalar data, excluding object and HTTP serialization overhead.</summary>
    public long MaximumBytes { get; }

    internal ServiceQueryLimits Override(int? maximumRows, long? maximumBytes) =>
        maximumRows is null && maximumBytes is null ? this : new(maximumRows ?? MaximumRows, maximumBytes ?? MaximumBytes);
}
