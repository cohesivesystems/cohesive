using Cohesive.Execution;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Execution;
using Cohesive.Processes.Runtime;
using Cohesive.Processes.IR;
using static Cohesive.Tests.ExecutionKernel.DurableTaskSequentialProcessInterpreterTests;

namespace Cohesive.Tests.ExecutionKernel;

public sealed class ProcessCompensationInspectionTests
{
    [Fact]
    public void ReceiptLinksRemainExplicitAcrossReplyOrderAndCancellation()
    {
        var (plan, bindings) = ParallelCompensationTests.Shipping(cancellable: true);
        var start = Start(plan, "private-order");
        var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var step = ProcessReferenceInterpreter.Activate(plan, initial,
            Activation(initial, ProcessActivationCause.Start, start), RejectingHost.Instance);
        var reserve = Request();
        Assert.Equal(ProcessReceiptStatus.Pending, Assert.Single(Inspect().Effects).Forward.Status);
        int index = 0;
        Confirm(reserve);
        var first = Request();
        step = ProcessReferenceInterpreter.Activate(plan, step.State,
            Activation(step.State, ProcessActivationCause.Continue, start), RejectingHost.Instance);
        var second = Request();
        Confirm(second);
        var partial = Inspect();
        Assert.True(partial.HasScopedRequests);
        Assert.Equal(2, partial.Effects.Count(e => e.Status == ProcessCorrectionStatus.Eligible));
        Assert.Equal("release", Effect(partial, "reserve").CorrectionContract!.Definition.DefinitionId.Value);
        Assert.Equal(first.Context.EmissionId, Assert.Single(partial.Effects,
            e => e.Forward.Status == ProcessReceiptStatus.Pending).Forward.Emission);
        Assert.All(partial.Effects, e => Assert.Null(e.Correction));

        step = ProcessCancellationCompensationTests.Cancel(plan, step.State, start, "cancel/order");
        Assert.Equal(ProcessCancellationFinalizationPhase.Compensating, Inspect().Cancellation);
        Assert.All(Inspect().Effects, e => Assert.Null(e.Correction));
        Confirm(first);
        var undo = Request();
        Assert.Equal(undo.Context.EmissionId, Assert.Single(Inspect().Effects,
            e => e.Status == ProcessCorrectionStatus.Compensating).Correction!.Emission);
        step = ProcessReferenceInterpreter.Activate(plan, step.State,
            Activation(step.State, ProcessActivationCause.Continue, start), RejectingHost.Instance);
        var sibling = Request();
        Confirm(sibling);
        var reversing = Inspect();
        Assert.Single(reversing.Effects, e => e.Status == ProcessCorrectionStatus.Compensated);
        Assert.Equal(ProcessCorrectionStatus.Eligible, Effect(reversing, "reserve").Status);
        Confirm(undo);
        Confirm(Request());
        var final = Inspect();
        CheckCancelledCheckout(final, durable: false);
        Assert.DoesNotContain("private-", System.Text.Json.JsonSerializer.Serialize(final));
        var other = ParallelCompensationTests.Shipping().Plan;
        Assert.Throws<ArgumentException>(() => other.InspectCompensation(step.State));

        ProcessCompensationEvidence Inspect() => plan.InspectCompensation(step.State);
        RequestEnvelope Request() => Assert.IsType<RequestEnvelope>(Assert.Single(step.Emissions));
        void Confirm(RequestEnvelope request)
        {
            var committed = new RequestResultOutcome(new("committed"), StringValue($"private-receipt-{index}"));
            var reply = ProcessCancellationCompensationTests.Reply(plan, bindings, request, committed, ++index);
            step = ProcessReferenceInterpreter.Activate(plan, step.State,
                Activation(step.State, ProcessActivationCause.Interaction, start, inputs: [reply]), RejectingHost.Instance);
        }
    }

    internal static ProcessCompensationEffect Effect(ProcessCompensationEvidence evidence, string protocol) =>
        Assert.Single(evidence.Effects, e => e.Forward.Contract.Definition.DefinitionId.Value == protocol);

    // One independently specified checkout contract for all three interpreters.
    internal static void CheckCancelledCheckout(ProcessCompensationEvidence evidence, bool durable)
    {
        Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, evidence.Terminal);
        Assert.Equal(ProcessCancellationFinalizationPhase.Acknowledged, evidence.Cancellation);
        Assert.False(evidence.RequiresIntervention);
        Assert.Equal(3, evidence.Effects.Length);
        foreach (var (forward, correction) in new[] { ("reserve", "release"), ("authorize", "revoke"), ("hold", "drop") })
        {
            var effect = Effect(evidence, forward);
            Assert.Equal("shipping", effect.Scope.Value);
            Assert.Equal(forward == "reserve" ? null : "checkout", effect.NestedScope);
            Assert.Equal(ProcessReceiptStatus.Confirmed, effect.Forward.Status);
            Assert.Equal(ProcessCorrectionStatus.Compensated, effect.Status);
            Assert.Equal(ProcessCompensationTrigger.Cancellation, effect.Trigger);
            Assert.NotNull(effect.Forward.Reply);
            Assert.NotNull(effect.Correction);
            Assert.NotNull(effect.Correction.Reply);
            Assert.Equal(correction, effect.Correction.Contract.Definition.DefinitionId.Value);
            Assert.Equal(effect.CorrectionContract, effect.Correction.Contract);
            Assert.NotEqual(effect.Forward.Emission, effect.Correction.Emission);
            Assert.Equal(durable, effect.Correction.Operation.HasValue);
        }
    }

    [Fact]
    public void AReceiptRemainsEligibleAtADurableCutWithinTheScope()
    {
        var reserve = Protocol("reserve");
        var release = Protocol("release");
        var book = Protocol("book");
        var protocols = new[] { reserve, release, book };
        var bindings = new DurableRequestBindingCatalog(protocols.Select(p => BindShippingRequest(p)));
        var validation = InteractionContractCatalog.TryCreate([.. protocols.SelectMany(p => p.Documents)], out var catalog);
        Assert.True(validation.IsValid, Format(validation.Diagnostics));
        var compiled = new PausedCheckout(bindings, reserve, release, book).Definition.Compile(new(interactionContracts: catalog));
        Assert.True(compiled.IsSuccessful, Format(compiled.Validation.Diagnostics));
        var plan = compiled.Plan!;
        var start = Start(plan, "order");
        var initial = ProcessReferenceInterpreter.Create(plan, start.Receipt);
        var first = ProcessReferenceInterpreter.Activate(plan, initial,
            Activation(initial, ProcessActivationCause.Start, start), RejectingHost.Instance);
        var request = Assert.IsType<RequestEnvelope>(Assert.Single(first.Emissions));
        var reply = ProcessCancellationCompensationTests.Reply(plan, bindings, request,
            new RequestResultOutcome(new("committed"), StringValue("reserved")), 1);
        var paused = ProcessReferenceInterpreter.Activate(plan, first.State,
            Activation(first.State, ProcessActivationCause.Interaction, start, inputs: [reply]), RejectingHost.Instance);
        Assert.Equal(ProcessWaitKind.DurableCut, Assert.Single(paused.State.Waits, wait => wait.Active).Kind);
        var effect = Assert.Single(plan.InspectCompensation(paused.State).Effects);
        Assert.Equal(ProcessCorrectionStatus.Eligible, effect.Status);
        Assert.Equal("release", effect.CorrectionContract!.Definition.DefinitionId.Value);
        Assert.Null(effect.Correction);
    }

    [Fact]
    public void WrongReceiptReferenceIsRejectedEvenWhenBothProtocolsUseStrings()
    {
        var (plan, _) = ParallelCompensationTests.Shipping(cancellable: true);
        var source = plan.Definition;
        var correction = source.Nodes.OfType<RequestProcessNode>().First(n =>
            n.Compensation?.Corrects != null && n.Contract.Definition.DefinitionId.Value == "revoke");
        var other = source.Nodes.OfType<RequestProcessNode>().Single(n => n.Contract.Definition.DefinitionId.Value == "hold");
        var bad = new RequestProcessNode(correction.Id, correction.Contract, correction.Payload,
            correction.Outcomes, correction.SettledResult, new(correction.Compensation!.Scope,
                correction.Compensation.NestedScope, other.Id, correction.Compensation.Trigger));
        Assert.NotEqual(correction, bad);
        var definition = new Cohesive.Processes.IR.ProcessDefinition(source.Input, source.Result, source.Entry,
            source.Nodes.Replace(correction, bad), source.RecoveryPolicy);
        var result = ProcessDefinitionValidator.Validate(definition, plan.ValidationContext);
        Assert.Contains(result.Diagnostics, d => d.Code == ProcessDefinitionDiagnosticCodes.CompensationSiteInvalid);
    }
}

[Process("shipping/paused-checkout", revision: "1")]
internal sealed partial class PausedCheckout(DurableRequestBindingCatalog bindings,
    RequestProtocol<string, Decisions> reserve, RequestProtocol<string, Decisions> release,
    RequestProtocol<string, Decisions> book) : ProcessModel<string, string>
{
    protected override async ProcessTask<string> Execute(ProcessContext process, string order)
    {
        var scope = process.Scope("shipping", bindings, "review");
        var receipt = await scope.Effect(reserve, order, release, "unavailable");
        await process.DurableCut();
        await scope.Effect(book, order, "declined");
        return "shipped";
    }
}
