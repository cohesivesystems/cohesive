using System.Collections.Immutable;
using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Integrations.Authoring;
using Cohesive.Model;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;

namespace Cohesive.Integrations;

// Local interpreter for the Request-only graph emitted by IngestionDefinitionDocuments.
// The compiled graph selects every next request and carries the preceding result as its input.
internal sealed class IngestionProcess : IProcessReferenceHost
{
    readonly CompiledProcessPlan plan;
    readonly InteractionAuthorityScope authority;
    readonly Dictionary<(RequestContractReference, bool Failure), (RequestTerminalOutcomeDefinition Result, ExecutionDefinitionReference Reply)> replies = [];
    internal ExecutionDefinitionReference Reference { get; }
    internal IngestionDefinition Definition { get; }
    internal ExecutionProvenance Origin => plan.Document.Metadata.Provenance;

    internal IngestionProcess(IntegrationCompilation compilation)
    {
        var binding = compilation.Binding!.GetDefinition<IngestionProviderBinding>();
        authority = new(binding.Consumer.Destination, binding.Consumer.Partition);
        Reference = binding.Contract.Ingestion;
        Definition = compilation.Documents.Single(d => d.Reference == Reference).GetDefinition<IngestionDefinition>();
        var documents = compilation.Documents.Where(d => d.Kind == InteractionContractDocuments.Kind).ToArray();
        var validation = InteractionContractCatalog.TryCreate(documents, out var catalog);
        if (!validation.IsValid) throw new InvalidOperationException(validation.Diagnostics[0].Message);
        var compiled = ProcessStaticCompiler.Compile(compilation.Process!, new(interactionContracts: catalog));
        plan = compiled.Plan ?? throw new InvalidOperationException(compiled.Validation.Diagnostics[0].Message);

        foreach (var document in documents)
        {
            if (document.GetDefinition<InteractionContractDefinition>() is not RequestContractDefinition contract) continue;
            var request = new RequestContractReference(document.Reference);
            foreach (var result in contract.Response.TerminalOutcomes)
            {
                var reply = documents.Single(d => d.GetDefinition<InteractionContractDefinition>() is ReplyContractDefinition r
                    && r.Request == request && r.Outcome == result.Id);
                replies.Add((request, result is RequestFailureDefinition), (result, reply.Reference));
            }
        }
    }

    internal async Task ExecuteAsync(object selection, Func<RequestEnvelope, Task<object>> dispatch, CancellationToken ct)
    {
        var run = Guid.NewGuid().ToString("N");
        ProcessActivation Activate(string id, ProcessActivationCause cause, ImmutableArray<ProcessActivationInput> inputs = default)
            => new(new(id), cause, DateTimeOffset.UtcNow, new(authority, new(run),
                new(InteractionDurabilityDemand.Durable, InteractionVisibilityDemand.AfterOriginCommit), Origin), inputs);

        var initial = ProcessReferenceInterpreter.Create(plan, new ProcessContinuationIdentity(new(run), new("attempt/1")),
            Value(plan.Definition.Input, selection));
        var decision = ProcessReferenceInterpreter.Activate(plan, initial, Activate("start", ProcessActivationCause.Start), this);
        CursorRefusal? refusal = null;
        while (decision.Disposition == ProcessActivationDisposition.DurableCut)
        {
            ct.ThrowIfCancellationRequested();
            var request = (RequestEnvelope)decision.Emissions.Single();
            var state = decision.State;
            var token = state.Tokens.Single();
            var output = await dispatch(request).ConfigureAwait(false);
            refusal = output as CursorRefusal;
            var (result, reference) = replies[(request.Contract, refusal is not null)];
            var value = Value(result.Schema.Contract, output);
            RequestTerminalOutcome outcome = refusal is null
                ? new RequestResultOutcome(result.Id, value) : new RequestFailureOutcome(result.Id, value);
            var id = "reply/" + request.Context.EmissionId.Value;
            var context = new InteractionEnvelopeContext(new(id),
                new ProcessInteractionOrigin(plan.DefinitionReference, new("ingestion/reply"), state.Continuation, new(id), token.Id),
                new(run), request.Context.EmissionId, authority, new(id), null,
                new(InteractionDurabilityDemand.Durable, InteractionVisibilityDemand.AfterOriginCommit), Origin);
            var reply = new ReplyEnvelope(InteractionEnvelope.CurrentSchemaVersion, context, new(reference), request.Context.EmissionId, outcome);
            var activation = Activate(id, ProcessActivationCause.Interaction,
                [new(new ProcessTokenInteractionTarget(state.Continuation, token.Id), reply)]);
            decision = ProcessReferenceInterpreter.Activate(plan, state, activation, this);
        }
        if (decision.Disposition == ProcessActivationDisposition.Failed && refusal is not null)
            throw new IngestionRejectedException(refusal.Decision);
        if (decision.Disposition != ProcessActivationDisposition.Completed)
            throw new InvalidOperationException($"Ingestion Process ended with {decision.Disposition}.");
    }

    static PortableValue Value(ValueContract contract, object payload) =>
        PortableValue.Concrete(contract, ObservationValue.FromJsonElement(JsonSerializer.SerializeToElement(payload)));

    ProcessOperationResult IProcessReferenceHost.InvokeTransition(ProcessTransitionInvocation invocation) => throw new NotSupportedException();
    ProcessOperationResult IProcessReferenceHost.EvaluateRelation(ProcessRelationEvaluation evaluation) => throw new NotSupportedException();
    ProcessSignalTargetResult IProcessReferenceHost.ResolveSignalTarget(ProcessSignalTargetResolution resolution) => throw new NotSupportedException();
}
