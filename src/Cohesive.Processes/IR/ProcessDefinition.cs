using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Cohesive.Execution;
using Cohesive.Model;

namespace Cohesive.Processes.IR;

/// <summary>Isolation required by an atomic Process. An absent demand leaves the Process unscoped.</summary>
public enum ProcessIsolation
{
    /// <summary>Each statement sees committed state. Consecutive reads can differ.</summary>
    ReadCommitted = 1,
    /// <summary>One transaction snapshot, with write skew possible.</summary>
    Snapshot = 2,
    /// <summary>Successful transactions must be equivalent to a serial execution.</summary>
    Serializable = 3
}

/// <summary>Canonical, portable semantic definition of one finite-activation Process graph.</summary>
/// <remarks>
/// Definition identity, revision, fingerprint, provenance, and descriptive metadata belong to the surrounding
/// <see cref="ExecutionDefinitionDocument"/>. This payload contains only fingerprint-bearing Process semantics.
/// It contains no callbacks, suspended host-language frames, runtime services, storage state, or compiled plans.
/// </remarks>
public sealed record ProcessDefinition : IImmutableExecutionDefinition
{
    /// <summary>Creates a normalized canonical Process definition.</summary>
    /// <param name="input">Typed Process invocation input contract.</param>
    /// <param name="result">Typed contract shared by successful and failed terminal Process results.</param>
    /// <param name="entry">Stable identity of the first Process node.</param>
    /// <param name="nodes">Set-like Process node table.</param>
    /// <param name="recoveryPolicy">Explicit behavior after a recoverable interruption.</param>
    /// <param name="atomicIsolation">If present, every operation participates in one atomic transaction.</param>
    [JsonConstructor]
    public ProcessDefinition(
        ValueContract input,
        ValueContract result,
        ExecutionNodeId entry,
        ImmutableArray<ProcessNode> nodes,
        ProcessRecoveryPolicy recoveryPolicy,
        ProcessIsolation? atomicIsolation = null)
    {
        Input = input;
        Result = result;
        Entry = entry;
        Nodes = ProcessIrCollections.NormalizeSet(nodes, CompareNodes);
        RecoveryPolicy = recoveryPolicy;
        AtomicIsolation = atomicIsolation;
    }

    /// <summary>Typed Process invocation input contract.</summary>
    public ValueContract Input { get; }

    /// <summary>Typed contract shared by successful and failed terminal Process results.</summary>
    public ValueContract Result { get; }

    /// <summary>Stable identity of the first Process node.</summary>
    public ExecutionNodeId Entry { get; }

    /// <summary>Process node table in deterministic stable-identity order.</summary>
    public ImmutableArray<ProcessNode> Nodes { get; }

    /// <summary>Derives the unique exact child Process references from the canonical node table.</summary>
    /// <remarks>
    /// References are ordered canonically and include lifecycle finalizers and partitioned invocations.
    /// This is a projection of authored semantics, not an independently maintained dependency graph.
    /// Semantic validation remains required before admitting the definition for execution.
    /// </remarks>
    /// <returns>The deterministic direct dependency set.</returns>
    public ImmutableArray<ExecutionDefinitionReference> GetProcessDependencies()
        => GetDependencies(includeDataOperations: false);

    /// <summary>Derives exact direct process, transition and hosted-query references from built-in nodes.</summary>
    /// <returns>Unique references in canonical order; extension-owned references are not included.</returns>
    public ImmutableArray<ExecutionDefinitionReference> GetDefinitionDependencies() => GetDependencies(includeDataOperations: true);

    ImmutableArray<ExecutionDefinitionReference> GetDependencies(bool includeDataOperations)
    {
        HashSet<ExecutionDefinitionReference> observed = [];
        foreach (var node in Nodes)
        {
            if (node is not null && ProcessRequestSemantics.TryProjectChild(node, out var child) && child.Process is { } reference)
                observed.Add(reference);
            if (includeDataOperations)
            {
                if (node is InvokeTransitionProcessNode transition) observed.Add(transition.Transition);
                else if (node is EvaluateRelationProcessNode query) observed.Add(query.Relation);
            }
        }
        return observed.OrderBy(static reference => reference,
            Comparer<ExecutionDefinitionReference>.Create(ExecutionDefinitionReference.CompareCanonical))
            .ToImmutableArray();
    }

    /// <summary>Explicit behavior after a recoverable interruption.</summary>
    public ProcessRecoveryPolicy RecoveryPolicy { get; }

    /// <summary>Root transaction demand. Absence preserves the original document encoding and semantics.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProcessIsolation? AtomicIsolation { get; }

    /// <summary>Compares Process definitions by complete normalized semantic value.</summary>
    /// <param name="other">Definition to compare with this value.</param>
    /// <returns><see langword="true"/> when all typed contracts, graph semantics, and recovery policy are equal.</returns>
    public bool Equals(ProcessDefinition? other) =>
        ReferenceEquals(this, other)
        || other is not null
        && Input == other.Input
        && Result == other.Result
        && Entry == other.Entry
        && RecoveryPolicy == other.RecoveryPolicy
        && AtomicIsolation == other.AtomicIsolation
        && Nodes.SequenceEqual(other.Nodes);

    /// <summary>Returns a structural hash code for the complete normalized Process definition.</summary>
    /// <returns>A hash code derived from contracts, entry, nodes, and recovery policy.</returns>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Input);
        hash.Add(Result);
        hash.Add(Entry);
        hash.Add(RecoveryPolicy);
        hash.Add(AtomicIsolation);
        foreach (var node in Nodes)
            hash.Add(node);
        return hash.ToHashCode();
    }

    static int CompareNodes(ProcessNode? left, ProcessNode? right)
    {
        if (ReferenceEquals(left, right))
            return 0;
        if (left is null)
            return -1;
        if (right is null)
            return 1;
        return StringComparer.Ordinal.Compare(left.Id.Value, right.Id.Value);
    }
}
