using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Processes.Runtime;
using static Cohesive.Tests.ExecutionKernel.DurableTaskSequentialProcessInterpreterTests;

namespace Cohesive.Tests.ExecutionKernel;

public sealed class ParallelReceiptMatrixTests
{
    [Theory]
    [InlineData("abc")]
    [InlineData("acb")]
    [InlineData("bac")]
    [InlineData("bca")]
    [InlineData("cab")]
    [InlineData("cba")]
    public void SettleBeforeReversingOnlyConfirmedMembers(string replyOrder)
    {
        var reserve = Protocol("reserve");
        var release = Protocol("release");
        var book = Protocol("book");
        var bookUndo = Protocol("unbook");
        var a = Protocol("a");
        var b = Protocol("b");
        var c = Protocol("c");
        var undo = Protocol("undo");
        var protocols = new[] { reserve, release, book, bookUndo, a, b, c, undo };
        var bindings = new DurableRequestBindingCatalog(protocols.Select(p => BindShippingRequest(p)));
        var process = new ThreeMembers(bindings, reserve, release, a, b, c, undo, book, bookUndo).Definition;
        var validation = InteractionContractCatalog.TryCreate([.. protocols.SelectMany(p => p.Documents)], out var catalog);
        Assert.True(validation.IsValid, Format(validation.Diagnostics));
        var compiled = process.Compile(new(interactionContracts: catalog));
        Assert.True(compiled.IsSuccessful, Format(compiled.Validation.Diagnostics));
        var plan = compiled.Plan!;
        var start = Start(plan, "order");
        for (int mask = 0; mask < 8; mask++)
        {
            var expected = "cba".Where(ch => (mask & (1 << (ch - 'a'))) != 0).Select(ch => ch.ToString()).ToArray();
            foreach (var refusal in expected.Prepend(""))
            {
                Run(expected, refusal, cancelAt: null);
                foreach (var sibling in replyOrder)
                    Run(expected, refusal, cancelAt: sibling.ToString());
                if (expected.Length != 0)
                    Run(expected, refusal, cancelAt: "undo");
            }
        }

        void Run(string[] expected, string refuseUndo, string? cancelAt)
        {
            var state = ProcessReferenceInterpreter.Create(plan, start.Receipt);
            var step = ProcessReferenceInterpreter.Activate(plan, state,
                Activation(state, ProcessActivationCause.Start, start), RejectingHost.Instance);
            var corrections = new List<string>();
            var pending = new List<RequestEnvelope>();
            int index = 0;
            bool released = false, booked = false, settled = false;
            while (step.State.Terminal.Kind == ExecutionTerminalOutcomeKind.None && index < 30)
            {
                pending.AddRange(step.Emissions.Cast<RequestEnvelope>());
                if (step.State.Tokens.Any(t => t.Disposition == ExecutionTokenDisposition.Ready))
                {
                    step = ProcessReferenceInterpreter.Activate(plan, step.State,
                        Activation(step.State, ProcessActivationCause.Continue, start), RejectingHost.Instance);
                    continue;
                }
                // Undo calls share one protocol, so order their replies by the
                // committed receipt they consume, independently of emission order.
                var batch = pending.OrderBy(request =>
                {
                    var name = request.Contract.Definition.DefinitionId.Value;
                    var member = name == "undo" ? request.Payload.Value.GetValueOrDefault().String! : name;
                    return replyOrder.IndexOf(member, StringComparison.Ordinal);
                }).ToArray();
                Assert.NotEmpty(batch);
                pending.Clear();
                var left = batch.Length;
                foreach (var request in batch)
                {
                    var name = request.Contract.Definition.DefinitionId.Value;
                    if (name == cancelAt && step.State.CancellationFinalization == null)
                    {
                        var before = step.State.OutstandingRequests.Select(r => r.Emission);
                        step = ProcessCancellationCompensationTests.Cancel(plan, step.State, start, "cancel/order");
                        Assert.Equal(before, step.State.OutstandingRequests.Select(r => r.Emission));
                        Assert.Empty(step.Emissions);
                    }
                    var data = request.Payload.Value.GetValueOrDefault().String;
                    if (name is "a" or "b" or "c")
                    {
                        Assert.Equal(3, batch.Length);
                        settled = left == 1;
                    }
                    if (name is "book" or "release" or "undo") Assert.True(settled);
                    if (name == "book") booked = true;
                    if (name == "release")
                    {
                        Assert.Equal(expected.Length, corrections.Count);
                        released = true;
                    }
                    if (name == "undo") corrections.Add(data!);
                    bool deny = name == "book" || (name is "a" or "b" or "c" && !expected.Contains(name)) ||
                        (name == "undo" && data == refuseUndo);
                    RequestTerminalOutcome outcome = deny
                        ? new RequestFailureOutcome(new("refused"), StringValue("denied"))
                        : new RequestResultOutcome(new("committed"), StringValue(name));
                    var reply = ProcessCancellationCompensationTests.Reply(plan, bindings, request, outcome, ++index);
                    step = ProcessReferenceInterpreter.Activate(plan, step.State,
                        Activation(step.State, ProcessActivationCause.Interaction, start, inputs: [reply]), RejectingHost.Instance);
                    if (--left > 0) Assert.Empty(step.Emissions);
                }
            }
            var evidence = plan.InspectCompensation(step.State);
            var corrected = evidence.Effects.Where(e => e.Correction != null).ToArray();
            Assert.Equal(refuseUndo != "", evidence.RequiresIntervention);
            Assert.Equal(corrections.Count + (released ? 1 : 0), corrected.Length);
            Assert.All(corrected, effect =>
            {
                Assert.Equal(ProcessReceiptStatus.Confirmed, effect.Forward.Status);
                // The first correction in a partial sweep can still be pending
                // when cancellation changes the trigger for the remaining suffix.
                var forward = effect.Forward.Contract.Definition.DefinitionId.Value;
                var original = cancelAt == null || cancelAt == "undo" && forward != "reserve" &&
                    (expected.Length == 3 || forward == expected[0]);
                Assert.Equal(original ? ProcessCompensationTrigger.Refusal : ProcessCompensationTrigger.Cancellation,
                    effect.Trigger);
            });
            var cancelled = cancelAt != null && refuseUndo == "";
            Assert.Equal(cancelled ? ExecutionTerminalOutcomeKind.Cancelled : ExecutionTerminalOutcomeKind.Failed,
                step.State.Terminal.Kind);
            Assert.Equal(expected.Length == 3 && cancelAt is null or "undo", booked);
            Assert.Equal(refuseUndo == "", released);
            if (expected.Length == 3)
            {
                // Every correction in a fully committed group is owed even if one fails.
                Assert.Equal(expected, corrections.OrderDescending());
            }
            else
            {
                var stop = Array.IndexOf(expected, refuseUndo);
                Assert.Equal(stop < 0 ? expected : expected[..(stop + 1)], corrections);
            }
            var detail = cancelled ? "cancelled" : refuseUndo != "" ? "review" : booked ? "booking" : "declined";
            Assert.Equal(ObservationValue.FromString(detail), step.State.Terminal.Detail?.Value?.Value);
        }
    }
}

[Process("shipping/three", revision: "1")]
internal sealed partial class ThreeMembers(DurableRequestBindingCatalog bindings,
    RequestProtocol<string, Decisions> reserve, RequestProtocol<string, Decisions> release,
    RequestProtocol<string, Decisions> a, RequestProtocol<string, Decisions> b, RequestProtocol<string, Decisions> c,
    RequestProtocol<string, Decisions> undo, RequestProtocol<string, Decisions> book,
    RequestProtocol<string, Decisions> unbook) : ProcessModel<string, string>
{
    protected override async ProcessTask<string> Execute(ProcessContext process, string order)
    {
        var scope = process.Scope("shipping", bindings, "review").CompensateOnCancellation("cancelled");
        var stock = await scope.Effect(reserve, order, release, "rejected");
        await scope.Parallel([scope.Branch("b", b, stock, undo), scope.Branch("c", c, stock, undo),
            scope.Branch("a", a, stock, undo)], "declined", new("group"));
        var label = await scope.Effect(book, order, unbook, "booking");
        return "done";
    }
}
