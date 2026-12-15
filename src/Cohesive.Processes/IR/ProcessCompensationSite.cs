using System.Text.Json.Serialization;
using Cohesive.Execution;

namespace Cohesive.Processes.IR;

/// <summary>Why the process entered a corrective path.</summary>
public enum ProcessCompensationTrigger
{
    /// <summary>Forward work.</summary>
    None = 0,
    /// <summary>A provider definitively refused a scoped request.</summary>
    Refusal = 1,
    /// <summary>An authored failure requested automatic recovery.</summary>
    Failure = 2,
    /// <summary>The author explicitly requested recovery, including a nested reversal.</summary>
    Explicit = 3,
    /// <summary>The process accepted cooperative cancellation.</summary>
    Cancellation = 4
}

/// <summary>Structural provenance of a scoped request. A correction references the
/// exact forward node that supplies its receipt, even if the same protocol is used twice.</summary>
public sealed record ProcessCompensationSite
{
    /// <summary>Creates immutable scope and receipt provenance for one request.</summary>
    [JsonConstructor]
    public ProcessCompensationSite(ExecutionNodeId scope, string? nestedScope,
        ExecutionNodeId? corrects = null, ProcessCompensationTrigger trigger = ProcessCompensationTrigger.None)
        => (Scope, NestedScope, Corrects, Trigger) = (scope, nestedScope, corrects, trigger);

    /// <summary>Root scope owning recovery.</summary>
    public ExecutionNodeId Scope { get; }

    /// <summary>Innermost declaring child, preserved across transfers to the parent.</summary>
    public string? NestedScope { get; }

    /// <summary>Original effect node. Null for forward work.</summary>
    public ExecutionNodeId? Corrects { get; }

    /// <summary>Normal route trigger. A shared sweep can also be entered during cancellation.</summary>
    public ProcessCompensationTrigger Trigger { get; }

    internal ProcessCompensationSite Correction(ExecutionNodeId effect, ProcessCompensationTrigger trigger) =>
        new(Scope, NestedScope, effect, trigger);
}
