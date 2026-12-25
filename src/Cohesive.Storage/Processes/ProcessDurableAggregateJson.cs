using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;

namespace Cohesive.Storage.Processes;

/// <summary>Canonical wire form of one Process aggregate, with each distinct piece of evidence stored once.</summary>
/// <remarks>
/// Every commit receipt retains the exact checkpoint it accepted. Successive checkpoints differ, but most of
/// their activations, operations and other evidence are the same. The wire form keeps one <c>evidence</c> object
/// keyed by content fingerprint. The current and retained checkpoints refer to it by fingerprint.
/// The in-memory model is unchanged and always holds complete checkpoints.
/// </remarks>
internal static class ProcessDurableAggregateJson
{
    const string EvidenceProperty = "evidence";
    const string FingerprintPrefix = "sha256-v1:";

    static readonly JsonSerializerOptions Options = ProcessDurableCheckpointJsonSerializer.CreateOptions();
    static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = Options.MaxDepth };

    // Evidence is deeply immutable, so its canonical bytes are a function of the instance. Entries live only as
    // long as the evidence they describe. A miss costs one encoding and never changes the result.
    static readonly ConditionalWeakTable<object, Evidence> Encoded = [];

    /// <summary>Encodes one aggregate as its unique canonical UTF-8 JSON.</summary>
    /// <param name="aggregate">Complete aggregate to encode.</param>
    /// <returns>Caller-owned canonical bytes.</returns>
    internal static byte[] Encode(ProcessDurableAggregateDocument aggregate)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        SortedDictionary<string, byte[]> evidence = new(StringComparer.Ordinal);
        var wire = new AggregateWire(
            Checkpoint: Refer(aggregate.Checkpoint, evidence),
            CommitReceipts: [.. aggregate.CommitReceipts.Select(receipt => new CommitReceiptWire(
                Id: receipt.Id,
                IntentFingerprint: receipt.IntentFingerprint,
                Snapshot: new(
                    Checkpoint: Refer(receipt.Snapshot.Checkpoint, evidence),
                    LocalState: Refer(receipt.Snapshot.LocalState, evidence),
                    Revision: receipt.Snapshot.Revision,
                    WorkerLease: receipt.Snapshot.WorkerLease)))],
            Evidence: default,
            LatestWorkerFence: aggregate.LatestWorkerFence,
            LocalMutationReceipts: aggregate.LocalMutationReceipts,
            LocalState: Refer(aggregate.LocalState, evidence),
            Revision: aggregate.Revision,
            WorkerLease: aggregate.WorkerLease);

        // Evidence is already canonical. Copy it into its ordinal position instead of parsing it again.
        using var envelope = JsonSerializer.SerializeToDocument(wire, Options);
        SortedDictionary<string, JsonElement> properties = new(StringComparer.Ordinal) { [EvidenceProperty] = default };
        foreach (var property in envelope.RootElement.EnumerateObject())
            properties.Add(property.Name, property.Value);
        using MemoryStream output = new(evidence.Sum(static item => item.Key.Length + item.Value.Length + 4) + 4096);
        using (Utf8JsonWriter writer = new(output))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in properties)
            {
                writer.WritePropertyName(name);
                if (name != EvidenceProperty)
                {
                    writer.WriteRawValue(CanonicalJsonWriter.GetCanonicalSequenceBytes(value), skipInputValidation: true);
                    continue;
                }
                writer.WriteStartObject();
                foreach (var (fingerprint, content) in evidence)
                {
                    writer.WritePropertyName(fingerprint);
                    writer.WriteRawValue(content, skipInputValidation: true);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return output.ToArray();
    }

    /// <summary>Decodes bytes that must equal the unique canonical encoding of their aggregate.</summary>
    /// <param name="content">Persisted UTF-8 JSON.</param>
    /// <param name="prior">
    /// Previously decoded aggregate whose identical evidence may be shared, or null. It affects only cost.
    /// </param>
    /// <returns>The validated aggregate.</returns>
    /// <exception cref="JsonException">The JSON or its evidence references are invalid.</exception>
    /// <exception cref="InvalidDataException">The bytes differ from the canonical encoding.</exception>
    /// <exception cref="ArgumentException">A decoded value violates a model invariant.</exception>
    internal static ProcessDurableAggregateDocument DecodeCanonical(
        ReadOnlyMemory<byte> content,
        ProcessDurableAggregateDocument? prior = null)
    {
        using var document = JsonDocument.Parse(content, DocumentOptions);
        var aggregate = Decode(document.RootElement, prior);
        return Encode(aggregate).AsSpan().SequenceEqual(content.Span)
            ? aggregate
            : throw new InvalidDataException("The Process aggregate differs from its unique canonical JSON encoding.");
    }

    /// <summary>Decodes an aggregate and checks every evidence fingerprint and reference.</summary>
    /// <param name="element">Aggregate wire object, borrowed for this call.</param>
    /// <param name="prior">Previously decoded aggregate whose identical evidence may be shared, or null.</param>
    /// <returns>The validated aggregate.</returns>
    /// <exception cref="JsonException">The JSON or its evidence references are invalid.</exception>
    /// <exception cref="ArgumentException">A decoded value violates a model invariant.</exception>
    internal static ProcessDurableAggregateDocument Decode(
        JsonElement element,
        ProcessDurableAggregateDocument? prior = null)
    {
        var wire = element.Deserialize<AggregateWire>(Options)
            ?? throw new JsonException("A Process aggregate cannot be null.");
        var evidence = new EvidenceReader(wire.Evidence, prior);
        var checkpoint = Resolve(wire.Checkpoint, evidence);
        var localState = evidence.Many<ProcessLocalState>(wire.LocalState);
        var receipts = ImmutableArray.CreateBuilder<ProcessDurableCommitReceiptDocument>(Required(wire.CommitReceipts).Length);
        foreach (var receipt in wire.CommitReceipts)
        {
            var snapshot = Required(Required(receipt).Snapshot);
            receipts.Add(new(
                id: receipt.Id,
                intentFingerprint: receipt.IntentFingerprint,
                snapshot: new(
                    checkpoint: Resolve(snapshot.Checkpoint, evidence),
                    revision: snapshot.Revision,
                    workerLease: snapshot.WorkerLease,
                    localState: evidence.Many<ProcessLocalState>(snapshot.LocalState))));
        }
        evidence.RequireAllReferenced();
        return new(
            checkpoint: checkpoint,
            revision: wire.Revision,
            workerLease: wire.WorkerLease,
            latestWorkerFence: wire.LatestWorkerFence,
            localState: localState,
            localMutationReceipts: Required(wire.LocalMutationReceipts),
            commitReceipts: receipts.MoveToImmutable());
    }

    static CheckpointWire Refer(ProcessDurableCheckpoint checkpoint, SortedDictionary<string, byte[]> evidence) => new(
        Activations: Refer(checkpoint.Activations, evidence),
        CompilationOptions: checkpoint.CompilationOptions,
        Continuation: Refer(checkpoint.Continuation, evidence),
        Control: Refer(checkpoint.Control, evidence),
        CreatedAtUtc: checkpoint.CreatedAtUtc,
        DurableOperations: Refer(checkpoint.DurableOperations, evidence),
        Emissions: Refer(checkpoint.Emissions, evidence),
        Inbox: Refer(checkpoint.Inbox, evidence),
        Operations: Refer(checkpoint.Operations, evidence),
        SchemaVersion: checkpoint.SchemaVersion,
        Start: Refer(checkpoint.Start, evidence),
        UpdatedAtUtc: checkpoint.UpdatedAtUtc);

    static ProcessDurableCheckpoint Resolve(CheckpointWire? wire, EvidenceReader evidence) => new(
        schemaVersion: Required(wire).SchemaVersion,
        start: evidence.One<ProcessStartReceipt>(wire!.Start),
        continuation: evidence.One<ProcessContinuationState>(wire.Continuation),
        control: evidence.One<ProcessControlState>(wire.Control),
        activations: evidence.Many<ProcessActivationCommitReceipt>(wire.Activations),
        operations: evidence.Many<ProcessOperationReceipt>(wire.Operations),
        inbox: evidence.Many<ProcessDurableInboxEntry>(wire.Inbox),
        emissions: evidence.Many<ProcessEmissionRecord>(wire.Emissions),
        durableOperations: evidence.Many<DurableOperationState>(wire.DurableOperations),
        createdAtUtc: wire.CreatedAtUtc,
        updatedAtUtc: wire.UpdatedAtUtc,
        compilationOptions: Required(wire.CompilationOptions));

    static ImmutableArray<string> Refer<T>(ImmutableArray<T> values, SortedDictionary<string, byte[]> evidence)
        where T : class
    {
        var references = ImmutableArray.CreateBuilder<string>(values.Length);
        foreach (var value in values)
            references.Add(Refer(value, evidence));
        return references.MoveToImmutable();
    }

    static string Refer<T>(T value, SortedDictionary<string, byte[]> evidence) where T : class
    {
        var encoded = Encoding(value);
        evidence.TryAdd(encoded.Fingerprint, encoded.Content);
        return encoded.Fingerprint;
    }

    static Evidence Encoding<T>(T value) where T : class => Encoded.GetValue(value, static instance =>
    {
        var content = StrictDocumentJson.GetCanonicalBytes((T)instance, Options);
        return new($"{FingerprintPrefix}{Convert.ToHexStringLower(SHA256.HashData(content))}", content);
    });

    static T Required<T>(T? value) where T : class =>
        value ?? throw new JsonException("A Process aggregate is missing a required value.");

    static ImmutableArray<T> Required<T>(ImmutableArray<T> values) =>
        values.IsDefault ? throw new JsonException("A Process aggregate is missing a required array.") : values;

    sealed record Evidence(string Fingerprint, byte[] Content);

    /// <summary>Resolves each fingerprint to one shared, verified instance per evidence type.</summary>
    sealed class EvidenceReader
    {
        readonly Dictionary<string, JsonElement> content = new(StringComparer.Ordinal);
        readonly Dictionary<(Type Type, string Fingerprint), object> resolved = [];
        readonly Dictionary<(Type Type, string Fingerprint), object> known = [];
        readonly HashSet<string> referenced = new(StringComparer.Ordinal);

        internal EvidenceReader(JsonElement evidence, ProcessDurableAggregateDocument? prior)
        {
            if (evidence.ValueKind != JsonValueKind.Object)
                throw new JsonException("Process aggregate evidence must be an object.");
            foreach (var item in evidence.EnumerateObject())
            {
                if (!content.TryAdd(item.Name, item.Value))
                    throw new JsonException($"Process aggregate evidence '{item.Name}' is duplicated.");
            }
            if (prior is null)
                return;
            Know(prior.Checkpoint);
            Know(prior.LocalState);
            foreach (var receipt in prior.CommitReceipts)
            {
                Know(receipt.Snapshot.Checkpoint);
                Know(receipt.Snapshot.LocalState);
            }
        }

        internal ImmutableArray<T> Many<T>(ImmutableArray<string> fingerprints) where T : class
        {
            var values = ImmutableArray.CreateBuilder<T>(Required(fingerprints).Length);
            foreach (var fingerprint in fingerprints)
                values.Add(One<T>(fingerprint));
            return values.MoveToImmutable();
        }

        internal T One<T>(string? fingerprint) where T : class
        {
            var key = (typeof(T), Required(fingerprint));
            if (resolved.TryGetValue(key, out var shared))
                return (T)shared;
            if (!content.TryGetValue(fingerprint!, out var element))
                throw new JsonException($"Process aggregate evidence '{fingerprint}' is absent.");
            if (!known.TryGetValue(key, out var value))
            {
                value = element.Deserialize<T>(Options)
                    ?? throw new JsonException($"Process aggregate evidence '{fingerprint}' cannot be null.");
                // Hash the typed value, not the received spelling. A mismatch also catches content the type drops.
                if (Encoding((T)value).Fingerprint != fingerprint)
                    throw new JsonException($"Process aggregate evidence '{fingerprint}' does not match its content.");
            }
            referenced.Add(fingerprint!);
            resolved.Add(key, value);
            return (T)value;
        }

        internal void RequireAllReferenced()
        {
            if (referenced.Count != content.Count)
                throw new JsonException("Process aggregate evidence contains an unreferenced entry.");
        }

        void Know(ProcessDurableCheckpoint checkpoint)
        {
            Know(checkpoint.Start);
            Know(checkpoint.Continuation);
            Know(checkpoint.Control);
            Know(checkpoint.Activations);
            Know(checkpoint.Operations);
            Know(checkpoint.Inbox);
            Know(checkpoint.Emissions);
            Know(checkpoint.DurableOperations);
        }

        void Know<T>(ImmutableArray<T> values) where T : class
        {
            foreach (var value in values)
                Know(value);
        }

        void Know<T>(T value) where T : class => known.TryAdd((typeof(T), Encoding(value).Fingerprint), value);
    }

    sealed record AggregateWire(
        CheckpointWire Checkpoint,
        ImmutableArray<CommitReceiptWire> CommitReceipts,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Evidence,
        [property: JsonConverter(typeof(StringEncodedInt64JsonConverter))] long LatestWorkerFence,
        ImmutableArray<ProcessDurableLocalMutationReceipt> LocalMutationReceipts,
        ImmutableArray<string> LocalState,
        ProcessStorageRevision Revision,
        ProcessWorkerLease? WorkerLease);

    sealed record CommitReceiptWire(
        ProcessCommitId Id,
        ProcessCommitFingerprint? IntentFingerprint,
        SnapshotWire Snapshot);

    sealed record SnapshotWire(
        CheckpointWire Checkpoint,
        ImmutableArray<string> LocalState,
        ProcessStorageRevision Revision,
        ProcessWorkerLease? WorkerLease);

    sealed record CheckpointWire(
        ImmutableArray<string> Activations,
        ProcessCompilationOptions CompilationOptions,
        string Continuation,
        string Control,
        DateTimeOffset CreatedAtUtc,
        ImmutableArray<string> DurableOperations,
        ImmutableArray<string> Emissions,
        ImmutableArray<string> Inbox,
        ImmutableArray<string> Operations,
        ExecutionIrSchemaVersion SchemaVersion,
        string Start,
        DateTimeOffset UpdatedAtUtc);
}

/// <summary>Applies the shared-evidence wire form wherever an aggregate is serialized.</summary>
sealed class ProcessDurableAggregateJsonConverter : JsonConverter<ProcessDurableAggregateDocument>
{
    /// <inheritdoc />
    public override ProcessDurableAggregateDocument Read(
        ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return ProcessDurableAggregateJson.Decode(document.RootElement);
    }

    /// <inheritdoc />
    public override void Write(
        Utf8JsonWriter writer, ProcessDurableAggregateDocument value, JsonSerializerOptions options) =>
        writer.WriteRawValue(ProcessDurableAggregateJson.Encode(value), skipInputValidation: true);
}
