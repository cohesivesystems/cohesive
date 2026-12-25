using System.Collections.Immutable;
using System.ComponentModel;
using Cohesive.Execution;
using Cohesive.Processes.IR;
using static Cohesive.Processes.Authoring.ProcessAuthoringIdentities;

namespace Cohesive.Processes.Authoring;

/// <summary>Generated frontend support for ordered array traversal in an atomic Boolean process.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class AtomicArrayExpansion
{
    /// <summary>Builds a finite length dispatch with a failed terminal for unsupported lengths.
    /// The branch factory runs at definition time and is never retained in the document.</summary>
    public static void MatchLength<TInput>(ProcessBuilder<TInput, bool> builder, ExecutionNodeId id,
        Expr items, int maximum, Func<int, ExecutionNodeId, ExecutionNodeId> branch,
        string sourceFile, int sourceLine, string sourceMember)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximum, 16);
        var integer = builder.Constant(0L, sourceFile, sourceLine, sourceMember).Contract;
        var count = builder.CanonicalValue<long>(new CallExpr(ExprFunctionNames.Count, [items], integer.Type),
            integer, sourceFile, sourceLine, sourceMember);
        var cases = ImmutableArray.CreateBuilder<ProcessMatchCase>(maximum + 1);
        for (int length = 0; length <= maximum; length++)
        {
            var arm = NodeFor(id, "length", length);
            var target = branch(length, arm);
            cases.Add(builder.MatchCase(arm, (long)length, builder.Edge(arm, "next", target,
                sourceFile, sourceLine, sourceMember), sourceFile, sourceLine, sourceMember));
        }
        var overflow = NodeFor(id, "overflow");
        var fail = NodeFor(id, "limit-exceeded");
        builder.Fail(fail, builder.Constant(false, sourceFile, sourceLine, sourceMember),
            sourceFile, sourceLine, sourceMember);
        var fallback = builder.Fallback(overflow, builder.Edge(overflow, "next", fail,
            sourceFile, sourceLine, sourceMember), sourceFile, sourceLine, sourceMember);
        builder.Match(id, CaseSelection.OrderedFirstMatch, BranchCompleteness.Fallback,
            count, cases.MoveToImmutable(), fallback, sourceFile, sourceLine, sourceMember);
    }
}
