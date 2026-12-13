using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.IR;
using CanonicalProcessDefinition = Cohesive.Processes.IR.ProcessDefinition;
using CanonicalProcessNode = Cohesive.Processes.IR.ProcessNode;

namespace Cohesive.Processes.Compilation;

/// <summary>Successful target-independent compilation plan for one exact canonical Process document.</summary>
/// <remarks>
/// The plan is an immutable executable index over canonical IR. It does not copy or replace the persisted
/// definition authority and contains no runtime state or infrastructure policy.
/// </remarks>
public sealed class CompiledProcessPlan
{
    readonly IReadOnlyDictionary<ExecutionNodeId, CanonicalProcessNode> nodes;
    internal bool HasReceiptCancellation { get; }
    internal ProcessCompensationIndex? Compensation { get; }

    internal bool TryGetNode(ExecutionNodeId id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CanonicalProcessNode? node) =>
        nodes.TryGetValue(id, out node);

    internal bool HasCancellationRoute(ExecutionNodeId node) =>
        nodes.TryGetValue(node, out var value) && value is RequestProcessNode request
        && (request.Outcomes.All(branch => branch.OnCancellation != null) || RecoveryJoin(node) != null);

    // Validation proves that every outcome of a group member goes directly to
    // its one all-join. This link is independent of branch names and reply order.
    internal JoinProcessNode? RecoveryJoin(ExecutionNodeId node) =>
        nodes.GetValueOrDefault(node) is RequestProcessNode { SettledResult: not null } request
        && nodes.GetValueOrDefault(request.Outcomes[0].Continuation.Edge.Target) is JoinProcessNode { OnCancellation: not null } join
            ? join : null;

    /// <summary>Whether cancellation must settle authored work before closing the attempt.</summary>
    public ProcessCancellationCompletionPolicy CancellationPolicy { get; }
    internal bool RequiresReadPolicy { get; }
    internal bool RequiresDurableReadProgress { get; }

    internal CompiledProcessPlan(
        ExecutionDefinitionDocument document,
        CanonicalProcessDefinition definition,
        ProcessDefinitionValidationContext validationContext,
        ProcessCompilationOptions options,
        ProcessEffectSummary effectSummary,
        ProcessCompensationIndex? compensation)
    {
        Compensation = compensation;
        Document = document;
        Definition = definition;
        HasReceiptCancellation = definition.Nodes.Any(node => node is JoinProcessNode { OnCancellation: not null }
            || node is RequestProcessNode request && request.Outcomes.Any(outcome => outcome.OnCancellation != null));
        CancellationPolicy = HasReceiptCancellation || definition.Nodes.Any(node => node is CancellationFinalizerProcessNode)
            ? ProcessCancellationCompletionPolicy.AuthoredFinalization
            : ProcessCancellationCompletionPolicy.Immediate;
        RequiresDurableReadProgress = definition.Nodes.Any(node => node is EvaluateRelationProcessNode { Policy.Progress: ProcessReadProgress.Durable });
        RequiresReadPolicy = definition.Nodes.Any(node => node is EvaluateRelationProcessNode { Policy: not null });
        ValidationContext = validationContext;
        Options = options;
        EffectSummary = effectSummary;
        DefinitionLink = ProcessDefinitionLink.FromValidatedProcess(document, definition);
        nodes = definition.Nodes.ToDictionary(static node => node.Id);
    }

    /// <summary>Exact fingerprinted Process definition document.</summary>
    public ExecutionDefinitionDocument Document { get; }

    /// <summary>Canonical typed Process definition projected from <see cref="Document"/>.</summary>
    public CanonicalProcessDefinition Definition { get; }

    /// <summary>Exact definition-link, interaction-contract, and shape evidence used to admit the plan.</summary>
    public ProcessDefinitionValidationContext ValidationContext { get; }

    /// <summary>
    /// Explicit demands retained after target-independent structural preflight for downstream realization proof.
    /// </summary>
    public ProcessCompilationOptions Options { get; }

    /// <summary>
    /// Deterministic compiler-derived effects and exact statically referenced resources. An ExternalInteraction
    /// effect may conservatively represent host-operation emissions whose resource set is not statically closed.
    /// </summary>
    public ProcessEffectSummary EffectSummary { get; }

    /// <summary>Exact child-Process linking evidence projected from this successfully compiled plan.</summary>
    /// <remarks>
    /// The canonical <see cref="Document"/> remains semantic authority. This immutable projection reuses the
    /// compiler's completed validation and is suitable for a parent Process validation context without revalidating
    /// or reprojecting the child document.
    /// </remarks>
    public ProcessDefinitionLink DefinitionLink { get; }

    /// <summary>Exact identity, revision, and semantic fingerprint of the compiled Process.</summary>
    public ExecutionDefinitionReference DefinitionReference => Document.Reference;

    /// <summary>Resolves one validated canonical node by stable identity.</summary>
    /// <param name="id">Stable node identity from this Process definition.</param>
    /// <returns>The canonical node indexed by <paramref name="id"/>.</returns>
    /// <exception cref="KeyNotFoundException"><paramref name="id"/> is not present in this plan.</exception>
    public CanonicalProcessNode GetNode(ExecutionNodeId id) => nodes[id];
}

/// <summary>Result of attempting target-independent Process compilation.</summary>
public sealed class ProcessCompilationResult
{
    internal ProcessCompilationResult(
        ExecutionDefinitionDocument document,
        CanonicalProcessDefinition? definition,
        CompiledProcessPlan? plan,
        DocumentValidationResult validation)
    {
        Document = document;
        Definition = definition;
        Plan = plan;
        Validation = validation;
    }

    /// <summary>Exact supplied execution-definition document.</summary>
    public ExecutionDefinitionDocument Document { get; }

    /// <summary>Typed Process payload when strict projection succeeded.</summary>
    public CanonicalProcessDefinition? Definition { get; }

    /// <summary>Executable plan only when canonical validation and structural guarantee-demand preflight succeed.</summary>
    public CompiledProcessPlan? Plan { get; }

    /// <summary>Deterministically ordered document, linking, expression, graph, and guarantee-demand diagnostics.</summary>
    public DocumentValidationResult Validation { get; }

    /// <summary>Whether compilation produced a complete executable plan.</summary>
    public bool IsSuccessful => Plan is not null && Validation.IsValid;
}

// Present only for plans with scoped requests. The validation context owns no
// other references to these maps after compilation.
internal sealed record ProcessCompensationIndex(
    IReadOnlyDictionary<ExecutionNodeId, RequestContractReference> Protocols,
    ILookup<ExecutionNodeId, ExecutionNodeId> Successors);
