using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Execution;
using Cohesive.Model.Serialization;

namespace Cohesive.Storage.Processes;

/// <summary>The previous inline wire layout. The current constructors validate both generations.</summary>
internal static class ProcessDurableStoreV2
{
    internal static readonly ExecutionIrSchemaVersion Version = new("cohesive-process-durable-store/v2");
    static readonly JsonSerializerOptions Options = ProcessDurableCheckpointJsonSerializer.CreateOptions();

    // Field order matters to legacy whole-document fingerprints. PostgreSQL pages instead use sorted canonical JSON.
    sealed record Document(ExecutionIrSchemaVersion SchemaVersion, ImmutableArray<Aggregate> Aggregates);

    sealed record Aggregate(
        ProcessDurableCheckpoint Checkpoint,
        ProcessStorageRevision Revision,
        ProcessWorkerLease? WorkerLease,
        [property: JsonConverter(typeof(StringEncodedInt64JsonConverter))] long LatestWorkerFence,
        ImmutableArray<ProcessLocalState> LocalState,
        ImmutableArray<ProcessDurableLocalMutationReceipt> LocalMutationReceipts,
        ImmutableArray<ProcessDurableCommitReceiptDocument> CommitReceipts)
    {
        internal static Aggregate From(ProcessDurableAggregateDocument value) => new(
            value.Checkpoint, value.Revision, value.WorkerLease, value.LatestWorkerFence,
            value.LocalState, value.LocalMutationReceipts, value.CommitReceipts);

        internal ProcessDurableAggregateDocument Restore() => new(
            Checkpoint, Revision, WorkerLease, LatestWorkerFence, LocalState, LocalMutationReceipts, CommitReceipts);
    }

    internal static string Serialize(ProcessDurableStoreDocument document) =>
        JsonSerializer.Serialize(new Document(Version, [.. document.Aggregates.Select(Aggregate.From)]), Options);

    internal static ProcessDurableAggregateDocument Restore(JsonElement element) =>
        (element.Deserialize<Aggregate>(Options) ?? throw new JsonException("A v2 Process aggregate cannot be null.")).Restore();

    internal static byte[] Encode(ProcessDurableAggregateDocument value) =>
        StrictDocumentJson.GetCanonicalBytes(Aggregate.From(value), Options);

    internal static ProcessDurableAggregateDocument DecodeCanonical(ReadOnlyMemory<byte> content)
    {
        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = Options.MaxDepth });
        var value = Restore(document.RootElement);
        if (!content.Span.SequenceEqual(Encode(value)))
            throw new InvalidDataException("The inline Process aggregate differs from its canonical encoding.");
        return value;
    }
}
