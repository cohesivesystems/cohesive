using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cohesive.Execution;
using Cohesive.Storage.Processes;

namespace Cohesive.Tests.ExecutionKernel;

public sealed class ProcessDurableAggregateJsonTests
{
    // References, revision, identities and timestamps for one receipt. The fixture checkpoint is far larger.
    const int MaximumReceiptBytes = 2_048;

    static readonly ProcessDurableCheckpoint Checkpoint = ProcessDurabilityTestFixture.Create().Checkpoint;

    [Fact]
    public void Encode_AddsOnlyReferencesForACheckpointWhoseEvidenceIsAlreadyRetained()
    {
        var checkpointBytes = ProcessDurableCheckpointJsonSerializer.GetCanonicalBytes(Checkpoint).Length;
        Assert.True(checkpointBytes > 4 * MaximumReceiptBytes);
        var previous = ProcessDurableAggregateJson.Encode(Aggregate(receipts: 1)).Length;
        for (var receipts = 2; receipts <= 20; receipts++)
        {
            var current = ProcessDurableAggregateJson.Encode(Aggregate(receipts)).Length;
            Assert.InRange(current - previous, 1, MaximumReceiptBytes);
            previous = current;
        }
    }

    [Fact]
    public void Encode_AddsNewEvidenceOnceHoweverManyCheckpointsRetainIt()
    {
        Assert.Single(Checkpoint.Inbox);
        var without = Checkpoint.WithInbox([], Checkpoint.UpdatedAtUtc);
        var baseline = Evidence(Aggregate(without, [without, without])).Count;
        var added = Evidence(Aggregate(Checkpoint, [without, Checkpoint, Checkpoint]));

        Assert.Equal(baseline + 1, added.Count);
        Assert.Single(added, item => item.Value!["admittedAtUtc"] is not null);
    }

    [Fact]
    public void Encode_SharesLocalStateBetweenRetainedSnapshots()
    {
        ImmutableArray<ProcessLocalState> state = [new(
            Resource: "resource/a", Version: 1,
            Value: PortableValue.Concrete(ProcessDurabilityTestFixture.StringContract, ObservationValue.FromString(new('x', 50_000))),
            MutationIdentity: "mutation/a")];
        var aggregate = new ProcessDurableAggregateDocument(
            Checkpoint, new("3"), null, 0, state, [],
            [.. Enumerable.Range(0, 3).Select(index => new ProcessDurableCommitReceiptDocument(
                new($"commit/{index}"), null, new(Checkpoint, new("2"), null, state)))]);

        var content = ProcessDurableAggregateJson.Encode(aggregate);
        Assert.True(content.Length < 100_000 + ProcessDurableCheckpointJsonSerializer.GetCanonicalBytes(Checkpoint).Length);
        Assert.All(ProcessDurableAggregateJson.DecodeCanonical(content).CommitReceipts,
            receipt => Assert.Equal(state[0].Value, Assert.Single(receipt.Snapshot.LocalState).Value));
    }

    [Fact]
    public void Decode_RestoresEveryRetainedCheckpointExactly()
    {
        var aggregate = Aggregate(receipts: 5);
        var restored = ProcessDurableAggregateJson.DecodeCanonical(ProcessDurableAggregateJson.Encode(aggregate));

        Assert.Equal(Canonical(aggregate.Checkpoint), Canonical(restored.Checkpoint));
        Assert.Equal(aggregate.CommitReceipts.Length, restored.CommitReceipts.Length);
        foreach (var (expected, actual) in aggregate.CommitReceipts.Zip(restored.CommitReceipts))
        {
            Assert.Equal(expected.Id, actual.Id);
            Assert.Equal(expected.IntentFingerprint, actual.IntentFingerprint);
            Assert.Equal(expected.Snapshot.Revision, actual.Snapshot.Revision);
            Assert.Equal(expected.Snapshot.WorkerLease, actual.Snapshot.WorkerLease);
            Assert.Equal(Canonical(expected.Snapshot.Checkpoint), Canonical(actual.Snapshot.Checkpoint));
        }
        Assert.Equal(5, restored.CommitReceipts.Select(receipt => Canonical(receipt.Snapshot.Checkpoint)).Distinct().Count());
    }

    [Fact]
    public void Decode_SharesPriorEvidenceWithoutChangingTheResult()
    {
        var prior = ProcessDurableAggregateJson.DecodeCanonical(ProcessDurableAggregateJson.Encode(Aggregate(receipts: 1)));
        var content = ProcessDurableAggregateJson.Encode(Aggregate(receipts: 3));
        var shared = ProcessDurableAggregateJson.DecodeCanonical(content, prior);
        var fresh = ProcessDurableAggregateJson.DecodeCanonical(content);

        Assert.Same(prior.Checkpoint.Continuation, shared.Checkpoint.Continuation);
        Assert.Same(prior.Checkpoint.Activations[0], shared.CommitReceipts[2].Snapshot.Checkpoint.Activations[0]);
        Assert.NotSame(prior.Checkpoint.Continuation, fresh.Checkpoint.Continuation);
        Assert.Equal(content, ProcessDurableAggregateJson.Encode(shared));
        Assert.Equal(content, ProcessDurableAggregateJson.Encode(fresh));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Decode_RejectsAbsentUnreferencedOrAlteredEvidence(bool withPrior)
    {
        var aggregate = Aggregate(receipts: 2);
        var content = ProcessDurableAggregateJson.Encode(aggregate);
        var prior = withPrior ? ProcessDurableAggregateJson.DecodeCanonical(content) : null;
        Assert.NotNull(Read(static _ => { }));

        Assert.Throws<JsonException>(() => Read(static root => root["evidence"]!.AsObject().Remove(Key(root, "start"))));
        Assert.Throws<JsonException>(() => Read(static root =>
            root["evidence"]!["sha256-v1:" + new string('0', 64)] = new JsonObject()));
        Assert.Throws<JsonException>(() => Read(static root => root["checkpoint"]!["control"] = null));
        Assert.Throws<JsonException>(() => Read(static root => root["checkpoint"]!["start"] = Key(root, "control")));
        Assert.Throws<JsonException>(() => Read(static root => root.Remove("evidence")));

        // A reader holding verified evidence does not decode this entry again. The exact byte check rejects it.
        void Alter() => Read(static root => root["evidence"]![Key(root, "inbox")]!["admittedAtUtc"] =
            ProcessDurabilityTestFixture.AcceptedAtUtc.AddSeconds(1));
        if (withPrior)
            Assert.Throws<InvalidDataException>(Alter);
        else
            Assert.Throws<JsonException>(Alter);

        ProcessDurableAggregateDocument Read(Action<JsonObject> change)
        {
            var root = JsonNode.Parse(content, documentOptions: new() { MaxDepth = ProcessDurableCheckpointJsonSerializer.MaximumJsonDepth })!.AsObject();
            change(root);
            var options = new JsonSerializerOptions(ProcessDurableCheckpointJsonSerializer.CreateOptions())
                { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            return ProcessDurableAggregateJson.DecodeCanonical(Encoding.UTF8.GetBytes(root.ToJsonString(options)), prior);
        }

        static string Key(JsonObject root, string property)
        {
            var reference = root["checkpoint"]![property]!;
            return (reference is JsonArray values ? values[0]! : reference).GetValue<string>();
        }
    }

    [Fact]
    public void StoreDocument_AcceptsEquivalentSpellingAndRejectsMislabeledDocuments()
    {
        var json = ProcessDurableStoreJsonSerializer.Serialize(new(
            ProcessDurableStoreDocument.CurrentSchemaVersion, [Aggregate(receipts: 2)]));
        using var parsed = JsonDocument.Parse(json, new() { MaxDepth = ProcessDurableCheckpointJsonSerializer.MaximumJsonDepth });
        var indented = JsonSerializer.Serialize(parsed.RootElement,
            ProcessDurableCheckpointJsonSerializer.CreateOptions(Cohesive.Model.Serialization.PortableDocumentJsonFormatting.Indented));

        Assert.NotEqual(json, indented);
        Assert.Equal(json, ProcessDurableStoreJsonSerializer.Serialize(ProcessDurableStoreJsonSerializer.Deserialize(indented)));
        Assert.Throws<JsonException>(() => ProcessDurableStoreJsonSerializer.Deserialize(
            json.Replace("durable-store/v3", "durable-store/v2")));
        Assert.Throws<ArgumentException>(() => ProcessDurableStoreJsonSerializer.Deserialize(
            json.Replace("durable-store/v3", "durable-store/v99")));
        Assert.Throws<JsonException>(() => ProcessDurableStoreJsonSerializer.Deserialize(
            json.Replace("\"schemaVersion\":\"cohesive-process-durable-store/v3\"",
                "\"schemaVersion\":\"cohesive-process-durable-store/v2\",\"schemaVersion\":\"cohesive-process-durable-store/v3\"")));
    }

    [Fact]
    public async Task V2Document_MatchesPreviousWriterAndRoundTripsRetainedSnapshots()
    {
        var store = new InMemoryProcessDurableStore();
        await store.InitializeAsync(OperationContext.Create(), new("first"), Checkpoint);
        // Captured from the inline serializer at 1f3ecc1a for this deterministic test checkpoint.
        var prior = ProcessDurableStoreJsonSerializer.SerializeV2(store.CaptureDocument());
        Assert.Equal("b8efd3213533b1c7c7d8be94452b47a9ecbf46825d4d83a8c197de29df7299be",
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(prior))));

        var document = new ProcessDurableStoreDocument(
            ProcessDurableStoreDocument.CurrentSchemaVersion, [Aggregate(receipts: 8)]);
        var shared = ProcessDurableStoreJsonSerializer.Serialize(document);
        var inline = ProcessDurableStoreJsonSerializer.SerializeV2(document);
        Assert.True(shared.Length < inline.Length);
        Assert.Equal(shared, ProcessDurableStoreJsonSerializer.Serialize(ProcessDurableStoreJsonSerializer.Deserialize(inline)));
        Assert.Equal(inline, ProcessDurableStoreJsonSerializer.SerializeV2(ProcessDurableStoreJsonSerializer.Deserialize(shared)));
        Assert.Throws<JsonException>(() => ProcessDurableStoreJsonSerializer.Deserialize(
            inline.Replace("durable-store/v2", "durable-store/v3")));
    }

    static ProcessDurableAggregateDocument Aggregate(int receipts) => Aggregate(
        Checkpoint,
        [.. Enumerable.Range(0, receipts).Select(index =>
            Checkpoint.WithInbox(Checkpoint.Inbox, Checkpoint.UpdatedAtUtc.AddSeconds(index)))]);

    static ProcessDurableAggregateDocument Aggregate(
        ProcessDurableCheckpoint current, ImmutableArray<ProcessDurableCheckpoint> retained) => new(
        checkpoint: current,
        revision: new("100"),
        workerLease: null,
        latestWorkerFence: 0,
        localState: [],
        localMutationReceipts: [],
        commitReceipts: [.. retained.Select((checkpoint, index) => new ProcessDurableCommitReceiptDocument(
            id: new($"commit/{index:D4}"),
            intentFingerprint: new($"sha256-intent-v2:{index:D64}"),
            snapshot: new(checkpoint, new($"{index + 1}"), null, [])))]);

    static JsonObject Evidence(ProcessDurableAggregateDocument aggregate) =>
        JsonNode.Parse(ProcessDurableAggregateJson.Encode(aggregate))!["evidence"]!.AsObject();

    static string Canonical(ProcessDurableCheckpoint checkpoint) =>
        ProcessDurableCheckpointJsonSerializer.Serialize(checkpoint);
}
