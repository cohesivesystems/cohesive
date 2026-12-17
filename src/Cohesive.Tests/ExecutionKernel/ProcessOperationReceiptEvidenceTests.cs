using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Execution;
using Cohesive.Storage;
using Cohesive.Storage.Processes;

namespace Cohesive.Tests.ExecutionKernel;

public sealed class ProcessOperationReceiptEvidenceTests
{
    public sealed record Account(string Id, int Balance, string[] Tags);

    [Fact]
    public void PreparedOperationValuePreservesEvidenceAndIndependentPointReads()
    {
        var value = new EntityPointReadResult<Account>(new("a1", 42, ["original"]));
        var contract = new ValueContract(new JsonTypeRef(JsonTypeKind.Object));
        var operation = ProcessOperationResult.Completed(PortableValue.Concrete(contract, ObservationValue.FromObject(value)))
            .WithReceiptReference(ProcessDurabilityTestFixture.StringValue("receipt"));
        var options = ProcessDurableCheckpointJsonSerializer.CreateOptions();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(operation, options);
        var restored = JsonSerializer.Deserialize<ProcessOperationResult>(bytes, options)!;
        foreach (var result in new[] { operation, restored })
        {
            var first = result.RequireValue<EntityPointReadResult<Account>>();
            first.Entity!.Tags[0] = "changed";
            var second = result.RequireValue<EntityPointReadResult<Account>>();
            Assert.Equal("a1", second.Entity!.Id);
            Assert.Equal(42, second.Entity.Balance);
            Assert.Equal("original", Assert.Single(second.Entity.Tags));
            Assert.Equal(bytes, JsonSerializer.SerializeToUtf8Bytes(result, options));
        }

        var absent = ProcessOperationResult.Completed(PortableValue.Concrete(contract,
            ObservationValue.FromObject(new EntityPointReadResult<Account>(null))));
        Assert.Null(absent.RequireValue<EntityPointReadResult<Account>>().Entity);
    }

    [Fact]
    public void NoConcreteOperationValueCannotBeReadAsDefaultOrReceipt()
    {
        var contract = ProcessDurabilityTestFixture.StringContract;
        var receipt = ProcessDurabilityTestFixture.StringValue("private");
        foreach (var state in new[] { PortableValue.Unknown(contract), PortableValue.Absent(contract),
                     PortableValue.Missing(contract), PortableValue.Null(contract) })
        {
            var result = ProcessOperationResult.Completed(state).WithReceiptReference(receipt);
            Assert.Throws<InvalidOperationException>(() => result.RequireValue<bool>());
        }
        var failure = ProcessOperationResult.Failed(new("test.failure", DiagnosticSeverity.Error, "failed"));
        Assert.Throws<InvalidOperationException>(() => failure.RequireValue<string>());
        Assert.Throws<JsonException>(() => ProcessOperationResult.Completed(receipt).RequireValue<bool>());
    }

    [Fact]
    public void WarmBooleanEvidenceReadPreservesFalseWithoutAllocation()
    {
        var result = ProcessOperationResult.Completed(PortableValue.Concrete(
            new ValueContract(new ScalarTypeRef(ScalarTypeKind.Bool)), ObservationValue.FromBool(false)));
        Assert.False(result.RequireValue<bool>());
        var start = GC.GetAllocatedBytesForCurrentThread();
        bool any = false;
        for (int i = 0; i < 1024; i++)
            any |= result.RequireValue<bool>();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.False(any);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void TraceInteractionFields_RoundTripEvenOnAnInvalidEventAndCopiesAreIndependent()
    {
        var activation = Assert.Single(ProcessDurabilityTestFixture.Create().Checkpoint.Activations);
        var local = activation.Evidence.Trace.First(e => e.Kind == ProcessTraceEventKind.NodeEntered);
        var occurrence = new ProcessTraceOccurrenceEvidence(ExecutionTraceEvidenceDisclosure.Disclosed,
            ProcessTraceOccurrenceKind.Partition, "partition", local.Token, 0);
        // Deliberately inconsistent with NodeEntered: validation must see every supplied value.
        var populated = local with
        {
            Emission = new("emission"),
            EmissionFingerprint = new("fingerprint"),
            InputDisposition = ProcessInputAdmissionDisposition.Buffered,
            InputReason = ProcessInputAdmissionReason.Early,
            WaitRegistrationId = new("wait"),
            ProcessOccurrence = occurrence,
            RequestOutcome = new("outcome")
        };
        var options = ProcessDurableCheckpointJsonSerializer.CreateOptions();
        var flat = new
        {
            local.Sequence, local.Kind, local.Definition, local.Continuation, local.Activation, local.Token,
            local.Node, local.BranchOrClause, Emission = new EmissionId("emission"), local.Detail,
            local.SourceReferences, EmissionFingerprint = new InteractionEnvelopeContentFingerprint("fingerprint"),
            local.OperationOccurrence, InputDisposition = ProcessInputAdmissionDisposition.Buffered,
            InputReason = ProcessInputAdmissionReason.Early, WaitRegistrationId = new ProcessWaitRegistrationId("wait"),
            ProcessOccurrence = occurrence, RequestOutcome = new RequestTerminalOutcomeId("outcome")
        };
        var bytes = StrictDocumentJson.GetCanonicalBytes(flat, options);
        Assert.Equal(bytes, StrictDocumentJson.GetCanonicalBytes(populated, options));
        var restored = JsonSerializer.Deserialize<ProcessTraceEvent>(bytes, options)!;
        Assert.Equal(populated, restored with { SourceReferences = local.SourceReferences });
        var cleared = populated with
        {
            Emission = null, EmissionFingerprint = null, InputDisposition = null, InputReason = null,
            WaitRegistrationId = null, ProcessOccurrence = null, RequestOutcome = null
        };
        Assert.Null(local.Emission);
        Assert.Equal(local, cleared);
        Assert.Equal(local.GetHashCode(), cleared.GetHashCode());
        Assert.Equal(occurrence, populated.ProcessOccurrence);
        Assert.NotEqual(local, local with { InputReason = ProcessInputAdmissionReason.Unspecified });
    }

    [Fact]
    public void LocalTraceEvents_DoNotAllocateInteractionStoragePerEvent()
    {
        var activation = Assert.Single(ProcessDurabilityTestFixture.Create().Checkpoint.Activations);
        var e = activation.Evidence.Trace.First(item => item.Kind == ProcessTraceEventKind.NodeEntered);
        ProcessTraceEvent Create(int index) => new(index, e.Kind, e.Definition, e.Continuation,
            e.Activation, e.Token, e.Node, null, null, null, e.SourceReferences);
        GC.KeepAlive(Create(0));
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1024; i++)
            GC.KeepAlive(Create(i));
        var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.True(bytes <= 160 * 1024, $"Local trace used {bytes / 1024} bytes/event.");
    }

    [Fact]
    public void OmittedReference_PreservesLegacyCanonicalResultEncoding()
    {
        var result = ProcessOperationResult.Completed(ProcessDurabilityTestFixture.StringValue("done"));
        var options = ProcessDurableCheckpointJsonSerializer.CreateOptions();
        var legacy = new { result.Value, result.Emissions, result.Failure, result.IsSuccessful };
        Assert.Equal(StrictDocumentJson.GetCanonicalBytes(legacy, options),
            StrictDocumentJson.GetCanonicalBytes(result, options));
        var restored = JsonSerializer.Deserialize<ProcessOperationResult>(JsonSerializer.Serialize(legacy, options), options)!;
        Assert.Null(restored.ReceiptReference);
        Assert.Equal(result.Value, restored.Value);
    }

    [Fact]
    public void RetainedOperationReceipt_TransportsReferenceAndReplaysWithoutCallingHost()
    {
        var fixture = ProcessDurabilityTestFixture.Create();
        var operation = fixture.Operation;
        var key = new ProcessOperationOccurrence(operation.Continuation, operation.Activation,
            operation.Token, operation.Node, operation.Occurrence);
        var request = new EntityTransitionOperationRequest(key, operation.Context.AuthorityScope,
            operation.Definition, new(new("entity/customer"), new("customer/1")), operation.Input);
        var reference = EntityTransitionReceiptReferences.Project(request.Reference);
        var result = fixture.OperationResult.WithReceiptReference(reference);
        var converter = Cohesive.Adapters.DurableTask.DurableTaskProcessDataConverter.Create();
        var activityResult = Assert.IsType<ProcessOperationResult>(
            converter.Deserialize(converter.Serialize(result), typeof(ProcessOperationResult)));
        Assert.Equal(request.Reference, EntityTransitionReceiptReferences.Read(activityResult.ReceiptReference!));
        Assert.Throws<InvalidOperationException>(() => result.WithReceiptReference(ProcessDurabilityTestFixture.StringValue("different")));
        var receipt = new ProcessOperationReceipt(key, operation.Definition, result, operation.ObservedAtUtc);
        var options = ProcessDurableCheckpointJsonSerializer.CreateOptions();
        var retained = JsonSerializer.Deserialize<ProcessOperationReceipt>(JsonSerializer.Serialize(receipt, options), options)!;
        var host = new ProcessOperationReplayHost(new NoOperationsHost(), [retained]);
        var invocation = new ProcessTransitionInvocation(fixture.Plan.DefinitionReference, operation.Definition,
            ProcessDurabilityTestFixture.StringValue("customer/1"), operation.Input, operation.Continuation,
            operation.Activation, operation.Token, operation.Node, operation.Occurrence,
            operation.ObservedAtUtc, operation.Context);
        var replay = host.InvokeTransition(invocation);
        Assert.Equal(result.Value, replay.Value);
        Assert.Equal(request.Reference, EntityTransitionReceiptReferences.Read(replay.ReceiptReference!));
        Assert.Empty(host.Observations);
    }

    [Fact]
    public void Reference_RejectsUnresolvedValuesFailedOutcomesAndWrongLocatorContracts()
    {
        var success = ProcessOperationResult.Completed(ProcessDurabilityTestFixture.StringValue("done"));
        Assert.Throws<ArgumentException>(() => success.WithReceiptReference(
            PortableValue.Unknown(ProcessDurabilityTestFixture.StringContract)));
        var failed = ProcessOperationResult.Failed(new("test.failure", DiagnosticSeverity.Error, "failed"));
        Assert.Throws<ArgumentException>(() => failed.WithReceiptReference(ProcessDurabilityTestFixture.StringValue("receipt")));
        Assert.Throws<ArgumentException>(() => EntityTransitionReceiptReferences.Read(ProcessDurabilityTestFixture.StringValue("receipt")));
    }

    [Fact]
    public void Checkpoint_RejectsReceiptReferenceThatDoesNotMatchActivationEvidence()
    {
        var fixture = ProcessDurabilityTestFixture.Create();
        var original = Assert.Single(fixture.Checkpoint.Operations);
        var altered = new ProcessOperationReceipt(original.Key, original.OperationDefinition,
            original.Result.WithReceiptReference(ProcessDurabilityTestFixture.StringValue("unmatched/receipt")),
            original.RecordedAtUtc);
        var checkpoint = ProcessDurabilityTestFixture.CopyCheckpoint(fixture.Checkpoint, operations: [altered]);
        var validation = ProcessCheckpointCompatibilityValidator.Validate(fixture.Plan, checkpoint);
        Assert.False(validation.IsValid);
        Assert.Contains(validation.Diagnostics, item => item.Code == ProcessCheckpointDiagnosticCodes.OperationReceiptIncompatible);
    }

    [Fact]
    public void TraceProjection_RejectsReceiptReferenceOnNonOperationEvent()
    {
        var fixture = ProcessDurabilityTestFixture.Create();
        var activation = Assert.Single(fixture.Checkpoint.Activations);
        var index = Array.FindIndex(activation.Evidence.Trace.ToArray(), item => item.Kind != ProcessTraceEventKind.OperationCompleted);
        var trace = activation.Evidence.Trace.SetItem(index, activation.Evidence.Trace[index] with
            { ReceiptReference = ProcessDurabilityTestFixture.StringValue("unattributed/receipt") });
        var projected = ProcessExecutionTraceProjector.ProjectCommitted(activation.Evidence with { Trace = trace },
            activation.Disposition, activation.Sequence, fixture.Checkpoint.Definition, activation.Continuation,
            fixture.Checkpoint.Emissions.Select(item => item.Envelope));
        Assert.False(projected.IsSuccessful);
        Assert.Contains(projected.Validation.Diagnostics, item => item.Code == ExecutionTraceDiagnosticCodes.EventInvalid
            && item.Location!.EndsWith("/receiptReference", StringComparison.Ordinal));
    }

    sealed class NoOperationsHost : IProcessReferenceHost
    {
        public ProcessOperationResult InvokeTransition(ProcessTransitionInvocation invocation) => throw new InvalidOperationException("Replay must not invoke the host.");
        public ProcessOperationResult EvaluateRelation(ProcessRelationEvaluation evaluation) => throw new InvalidOperationException("Replay must not evaluate a relation.");
        public ProcessSignalTargetResult ResolveSignalTarget(ProcessSignalTargetResolution resolution) => throw new InvalidOperationException("Replay must not resolve a signal.");
    }
}
