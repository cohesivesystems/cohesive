using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.IR;

namespace Cohesive.Processes.Execution;

/// <summary>Prepared terminal reply mapping for one exact child-bearing Process node.</summary>
public sealed class ProcessChildTerminal
{
    readonly ExecutionDefinitionReference parent;
    readonly ProcessNode node;
    readonly ProcessChildOutcomeMapping mapping;
    readonly bool usesResultForFailures;

    /// <summary>Exact child plan verified at registration.</summary>
    public CompiledProcessPlan Child { get; }

    /// <summary>Request protocol declared by the parent at this node.</summary>
    public RequestContractReference Contract { get; }

    /// <summary>Checks the child plan and binds all terminal payloads before admitting work.</summary>
    /// <param name="parent">Compiled owner of the invocation.</param>
    /// <param name="nodeId">Stable child-bearing node in the owner.</param>
    /// <param name="child">Exact deployed child plan.</param>
    /// <exception cref="ArgumentException">The plans or terminal schemas are incompatible.</exception>
    /// <exception cref="KeyNotFoundException">The parent has no such node.</exception>
    public ProcessChildTerminal(CompiledProcessPlan parent, ExecutionNodeId nodeId, CompiledProcessPlan child)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(child);
        this.parent = parent.DefinitionReference;
        node = parent.GetNode(nodeId);
        if (!ProcessRequestSemantics.TryProjectChild(node, out var invocation) ||
            invocation.Process != child.DefinitionReference ||
            parent.ValidationContext.InteractionContracts is not { } catalog ||
            !catalog.TryResolve(invocation.Contract, out var document) || document is not RequestContractDefinition protocol)
            throw new ArgumentException($"Child '{nodeId.Value}' requires its exact plan and request contract.", nameof(child));

        Child = child;
        Contract = invocation.Contract;
        mapping = invocation.OutcomeMapping;
        // The compiler validates the outcome IDs and variants against the linked definition.
        // Check the actual deployed plan and prepare the payload convention once.
        var result = child.Definition.Result;
        if (protocol.Payload.Contract != child.Definition.Input ||
            protocol.Response.Find(mapping.Completed) is not RequestResultDefinition success ||
            success.Schema.Contract != result)
            throw new ArgumentException($"Child '{nodeId.Value}' has an incompatible input or result schema.", nameof(child));

        var failed = FailureSchema(mapping.Failed);
        var cancelled = FailureSchema(mapping.Cancelled);
        var terminated = FailureSchema(mapping.Terminated);
        // Materialization workers explicitly declare their result type for all four outcomes.
        usesResultForFailures = failed == result && cancelled == result && terminated == result;
        if (!usesResultForFailures && (failed != ProcessInvocationProtocolAuthoring.FailureContract ||
            cancelled != ProcessInvocationProtocolAuthoring.LifecycleContract ||
            terminated != ProcessInvocationProtocolAuthoring.LifecycleContract))
            throw new ArgumentException($"Child '{nodeId.Value}' has unsupported failure or lifecycle schemas.", nameof(parent));

        ValueContract FailureSchema(RequestTerminalOutcomeId id) =>
            protocol.Response.Find(id) is RequestFailureDefinition failure ? failure.Schema.Contract
                : throw new ArgumentException($"Child '{nodeId.Value}' has no failure outcome '{id.Value}'.", nameof(parent));
    }

    /// <summary>Checks the dynamic occurrence, including the issuing token and response wait.</summary>
    /// <param name="request">Request received at dispatch, reconciliation or cancellation.</param>
    /// <returns>Whether this request was derived from the bound parent and node.</returns>
    public bool MatchesInvocation(RequestEnvelope request) =>
        ProcessReferenceIdentities.TryGetCanonicalChildRegistration(parent, node, request, out _);

    /// <summary>Projects retained child evidence using the prevalidated terminal schemas.</summary>
    /// <param name="target">Original child occurrence from the validated request.</param>
    /// <param name="state">Recovered child state.</param>
    /// <param name="terminalNode">Node from the matching terminal trace.</param>
    /// <param name="outcome">Reply when the evidence can be materialized.</param>
    /// <param name="diagnostics">Child diagnostics in activation order, when retained by the runtime.</param>
    /// <returns>False for foreign, incomplete, undisclosed or invalid terminal evidence.</returns>
    public bool TryProject(ProcessChildRequestTarget target, ProcessContinuationState state, ExecutionNodeId terminalNode,
        [NotNullWhen(true)] out RequestTerminalOutcome? outcome, ImmutableArray<DocumentValidationDiagnostic> diagnostics = default)
    {
        outcome = null;
        var terminal = state.Terminal;
        if (target.Definition != Child.DefinitionReference || state.Definition != target.Definition ||
            target.OutcomeMapping != mapping || state.Continuation != target.Continuation ||
            terminal.Kind == ExecutionTerminalOutcomeKind.None ||
            terminal.Detail is { Disclosure: not ExecutionStatusDisclosure.Disclosed })
            return false;

        var id = mapping.For(terminal.Kind);
        if (terminal.Kind == ExecutionTerminalOutcomeKind.Completed || usesResultForFailures)
        {
            if (terminal.Kind == ExecutionTerminalOutcomeKind.Completed && terminal.Detail?.Value is null)
                return false;
            var value = terminal.Detail?.Value ?? PortableValue.Missing(Child.Definition.Result);
            if (value.Contract != Child.Definition.Result || value.State is PortableValueState.Unknown or PortableValueState.Failed)
                return false;
            outcome = terminal.Kind == ExecutionTerminalOutcomeKind.Completed
                ? new RequestResultOutcome(id, value)
                : new RequestFailureOutcome(id, value);
        }
        else
        {
            var value = terminal.Kind == ExecutionTerminalOutcomeKind.Failed
                ? PortableValue.Concrete(ProcessInvocationProtocolAuthoring.FailureContract,
                    ObservationValue.FromObject(new ProcessChildFailure(terminalNode, diagnostics)))
                : PortableValue.Concrete(ProcessInvocationProtocolAuthoring.LifecycleContract,
                    ObservationValue.FromObject(terminal.Kind));
            outcome = new RequestFailureOutcome(id, value);
        }
        return true;
    }
}
