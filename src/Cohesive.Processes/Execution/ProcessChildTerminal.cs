using System.Collections.Immutable;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Compilation;

namespace Cohesive.Processes.Execution;

/// <summary>Projects terminal child evidence into the exact invocation protocol declared by a parent.</summary>
public static class ProcessChildTerminal
{
    /// <summary>Checks the invocation against its issuing node before a child is started or cancelled.</summary>
    /// <param name="parent">Exact compiled parent owning the invocation.</param>
    /// <param name="request">Original request to check.</param>
    /// <returns>Whether the child occurrence, issuing token, request and response wait match the compiled parent.</returns>
    public static bool MatchesInvocation(CompiledProcessPlan parent, RequestEnvelope request)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(request);
        return request.Context.Origin is ProcessInteractionOrigin origin &&
            parent.TryGetNode(origin.Node, out var node) &&
            ProcessReferenceIdentities.TryGetCanonicalChildRegistration(parent.DefinitionReference, node, request, out _);
    }

    /// <summary>Builds the result, structured failure or lifecycle outcome for one child occurrence.</summary>
    /// <param name="parent">Compiled parent with its interaction contracts.</param>
    /// <param name="request">Original invocation emitted by the parent.</param>
    /// <param name="plan">Compiled child defining the expected result contract.</param>
    /// <param name="child">Retained child state from the matching definition and attempt.</param>
    /// <param name="terminalNode">Child node that supplied the terminal trace.</param>
    /// <param name="diagnostics">Child diagnostics in activation order, when retained.</param>
    /// <returns>The declared terminal reply payload. Cancellation never fabricates a business result.</returns>
    /// <exception cref="InvalidOperationException">The identities, terminal evidence or contracts disagree.</exception>
    public static RequestTerminalOutcome Project(CompiledProcessPlan parent, RequestEnvelope request,
        CompiledProcessPlan plan, ProcessContinuationState child, ExecutionNodeId terminalNode,
        ImmutableArray<DocumentValidationDiagnostic> diagnostics = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(child);
        if (!MatchesInvocation(parent, request) || request.ChildTarget is not { } target ||
            target.Definition != plan.DefinitionReference || target.Definition != child.Definition ||
            target.Continuation != child.Continuation)
            throw new InvalidOperationException("Child terminal evidence does not match the exact parent invocation.");

        var terminal = child.Terminal;
        if (terminal.Kind == ExecutionTerminalOutcomeKind.None ||
            terminal.Detail is { Disclosure: not ExecutionStatusDisclosure.Disclosed })
            throw new InvalidOperationException("Child has no materializable terminal outcome.");
        var id = target.OutcomeMapping.For(terminal.Kind);
        if (parent.ValidationContext.InteractionContracts is not { } catalog ||
            !catalog.TryResolve(request.Contract, out var document) || document is not RequestContractDefinition protocol ||
            protocol.Response.Find(id) is not { } declared)
            throw new InvalidOperationException("Child outcome is absent from the parent request contract.");

        var schema = declared.Schema.Contract;
        if (terminal.Kind == ExecutionTerminalOutcomeKind.Completed)
        {
            if (plan.Definition.Result != schema || terminal.Detail?.Value is not { } value || value.Contract != schema ||
                value.State is PortableValueState.Unknown or PortableValueState.Failed)
                throw new InvalidOperationException("Child result does not match the declared outcome.");
            return new RequestResultOutcome(id, value);
        }

        var detail = terminal.Kind == ExecutionTerminalOutcomeKind.Failed
            ? ObservationValue.FromObject(new ProcessChildFailure(terminalNode, diagnostics))
            : ObservationValue.FromObject(terminal.Kind);
        return new RequestFailureOutcome(id, PortableValue.Concrete(schema, detail));
    }
}
