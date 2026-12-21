using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Cohesive.Model.Serialization;
using Cohesive.Execution;
using Cohesive.Storage.Processes;

namespace Cohesive.Adapters.Postgres;

/// <summary>Bound the number of independent checkpoint histories in one PostgreSQL store.</summary>
internal sealed class PostgresProcessReaders
{
    internal const int Capacity = 16;
    readonly Lock gate = new();
    readonly Dictionary<ProcessInstanceId, PostgresProcessDurableStorePaging> readers = new(Capacity);
    readonly Queue<ProcessInstanceId> order = new(Capacity);

    // FIFO keeps hits read-only. All database access, verification and decoding
    // happen outside the lock. An in-flight reader remains safe after eviction.
    internal PostgresProcessDurableStorePaging For(ProcessInstanceId instanceId)
    {
        lock (gate)
        {
            if (readers.TryGetValue(instanceId, out var reader))
                return reader;

            if (readers.Count == Capacity)
                readers.Remove(order.Dequeue());
            reader = new(instanceId);
            readers.Add(instanceId, reader);
            order.Enqueue(instanceId);
            return reader;
        }
    }
}

/// <summary>Deterministic canonical aggregate paging for one addressed Process instance.</summary>
internal sealed class PostgresProcessDurableStorePaging(ProcessInstanceId instanceId)
{
    internal const string Format = "cohesive-postgres-process-pages/content-defined-sha256-v1";
    const string FingerprintPrefix = "sha256-v1:";
    static readonly ulong[] Gear = CreateGear();
    static readonly JsonSerializerOptions JsonOptions = ProcessDurableCheckpointJsonSerializer.CreateOptions();

    internal static PostgresProcessDurablePagedAggregate Page(
        ProcessDurableAggregateDocument aggregate,
        PostgresProcessDurableStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        ArgumentNullException.ThrowIfNull(options);
        var content = StrictDocumentJson.GetCanonicalBytes(aggregate, JsonOptions);
        RequireAggregateBound(content.Length, options);
        var pages = ImmutableArray.CreateBuilder<PostgresProcessDurablePage>();
        var offset = 0;
        while (offset < content.Length)
        {
            var length = NextPageLength(content, offset, options);
            var pageContent = ImmutableArray.Create(content.AsSpan(offset, length).ToArray());
            pages.Add(new(
                Fingerprint: Fingerprint(pageContent.AsSpan()),
                Content: pageContent));
            offset = checked(offset + length);
        }

        var retained = pages.ToImmutable();
        return new(
            AggregateFingerprint: Fingerprint(content),
            AggregateBytes: content.Length,
            Manifest: string.Join('\n', retained.Select(static page => page.Fingerprint)),
            Pages: retained,
            IsTerminal: IsTerminal(aggregate));
    }

    internal static bool IsTerminal(ProcessDurableAggregateDocument aggregate) =>
        aggregate.Checkpoint.Continuation.Terminal.Kind != ExecutionTerminalOutcomeKind.None;

    // One weak entry per reader. Neither caller-owned buffers nor uncommitted graphs
    // enter the cache. Collection or concurrent replacement only costs a fresh decode.
    sealed record Entry(byte[] Content, ProcessDurableAggregateDocument Aggregate);
    WeakReference<Entry>? previous;

    internal ProcessDurableAggregateDocument Reconstruct(
        string aggregateFingerprint,
        long aggregateBytes,
        string manifest,
        IReadOnlyDictionary<string, ImmutableArray<byte>> pages,
        PostgresProcessDurableStoreOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateFingerprint);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(options);
        if (aggregateBytes <= 0 || aggregateBytes > int.MaxValue)
        {
            throw new InvalidDataException(
                $"The PostgreSQL Process aggregate declares unsupported byte length {aggregateBytes}.");
        }
        RequireAggregateBound(aggregateBytes, options);
        var fingerprints = ParseManifest(manifest);
        var content = GC.AllocateUninitializedArray<byte>((int)aggregateBytes);
        var offset = 0;
        foreach (var fingerprint in fingerprints)
        {
            if (!pages.TryGetValue(fingerprint, out var page) || page.IsDefaultOrEmpty)
            {
                throw new InvalidDataException(
                    $"The PostgreSQL Process aggregate page '{fingerprint}' is absent or empty.");
            }
            if (page.Length > options.MaximumPageBytes)
            {
                throw new InvalidDataException(
                    $"The PostgreSQL Process aggregate page '{fingerprint}' exceeds the configured page bound.");
            }
            if (!string.Equals(Fingerprint(page.AsSpan()), fingerprint, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"The PostgreSQL Process aggregate page '{fingerprint}' does not match its content.");
            }
            if (page.Length > content.Length - offset)
            {
                throw new InvalidDataException(
                    "The PostgreSQL Process aggregate page manifest exceeds its declared byte length.");
            }
            page.AsSpan().CopyTo(content.AsSpan(offset));
            offset += page.Length;
        }
        if (offset != content.Length)
        {
            throw new InvalidDataException(
                "The PostgreSQL Process aggregate pages do not fill the declared byte length.");
        }
        if (!string.Equals(Fingerprint(content), aggregateFingerprint, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The PostgreSQL Process aggregate fingerprint does not match its reconstructed canonical content.");
        }

        // Always verify the current root and pages first. Only identical bytes may
        // share the immutable result of a prior successful canonical round trip.
        var prior = Volatile.Read(ref previous);
        Entry? entry = null;
        if (prior is not null && prior.TryGetTarget(out entry)
            && content.AsSpan().SequenceEqual(entry.Content))
        {
            return entry.Aggregate;
        }

        ProcessDurableAggregateDocument aggregate;
        try
        {
            aggregate = entry is not null && !entry.Aggregate.CommitReceipts.IsEmpty
                ? DecodeSuccessor(content, entry)
                : DecodeCanonical(content);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "The PostgreSQL Process aggregate is not a valid canonical durable-store aggregate.",
                exception);
        }
        if (aggregate.InstanceId != instanceId)
        {
            throw new InvalidDataException(
                $"Process aggregate root '{instanceId.Value}' reconstructed content for '{aggregate.InstanceId.Value}'.");
        }
        Volatile.Write(ref previous, new WeakReference<Entry>(new(content, aggregate)));
        return aggregate;
    }

    static ProcessDurableAggregateDocument DecodeCanonical(ReadOnlySpan<byte> content)
    {
        var aggregate = JsonSerializer.Deserialize<ProcessDurableAggregateDocument>(content, JsonOptions)
            ?? throw new JsonException("A PostgreSQL Process aggregate cannot deserialize to null.");
        var canonical = StrictDocumentJson.GetCanonicalBytes(aggregate, JsonOptions);
        if (!canonical.AsSpan().SequenceEqual(content))
        {
            throw new InvalidDataException(
                "The PostgreSQL Process aggregate differs from its unique canonical JSON encoding.");
        }
        return aggregate;
    }

    // Lease changes retain all receipts. A commit can insert one at any ordinal.
    // Keep only the new item in the temporary envelope, then let the authoritative
    // aggregate constructor validate the complete ordered history and instance.
    static ProcessDurableAggregateDocument DecodeSuccessor(ReadOnlySpan<byte> content, Entry prior)
    {
        var receipts = prior.Aggregate.CommitReceipts;
        var old = new Utf8JsonReader(prior.Content, ReaderOptions);
        var next = new Utf8JsonReader(content, ReaderOptions);
        if (!FindHistory(ref old) || !FindHistory(ref next))
            return DecodeCanonical(content);

        int start = (int)next.BytesConsumed;
        int inserted = -1;
        Range insertion = default;
        for (int i = 0; i < receipts.Length; i++)
        {
            if (!NextReceipt(ref old, out var known) ||
                !NextReceipt(ref next, out var current))
                return DecodeCanonical(content);
            if (content[current].SequenceEqual(prior.Content.AsSpan(known)))
                continue;
            if (inserted >= 0 || !NextReceipt(ref next, out var following)
                || !content[following].SequenceEqual(prior.Content.AsSpan(known)))
                return DecodeCanonical(content);
            inserted = i;
            insertion = current;
        }
        if (inserted < 0 && content[(int)next.BytesConsumed..].StartsWith(","u8))
        {
            if (!NextReceipt(ref next, out insertion))
                return DecodeCanonical(content);
            inserted = receipts.Length;
        }
        var tail = content[(int)next.BytesConsumed..];
        if (!tail.StartsWith("]"u8))
            return DecodeCanonical(content);

        // Only whole, previously verified objects and literal comma separators
        // were removed. All other bytes must still round-trip exactly.
        var added = content[insertion];
        var reduced = GC.AllocateUninitializedArray<byte>(start + added.Length + tail.Length);
        content[..start].CopyTo(reduced);
        added.CopyTo(reduced.AsSpan(start));
        tail.CopyTo(reduced.AsSpan(start + added.Length));
        var changed = DecodeCanonical(reduced);
        if (inserted >= 0)
            receipts = receipts.Insert(inserted, changed.CommitReceipts.Single());
        return new(changed.Checkpoint, changed.Revision, changed.WorkerLease, changed.LatestWorkerFence,
            changed.LocalState, changed.LocalMutationReceipts, receipts);
    }

    static readonly JsonReaderOptions ReaderOptions = new() { MaxDepth = JsonOptions.MaxDepth };

    static bool FindHistory(ref Utf8JsonReader reader)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            return false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("commitReceipts"u8))
                return reader.Read() && reader.TokenType == JsonTokenType.StartArray;
            reader.Skip();
        }
        return false;
    }

    static bool NextReceipt(ref Utf8JsonReader reader, out Range receipt)
    {
        receipt = default;
        // A JSON reader accepts whitespace. The canonical spelling permits exactly
        // one comma between objects and no space on either side of the comma.
        long expected = reader.BytesConsumed + (reader.TokenType == JsonTokenType.StartArray ? 0 : 1);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject || reader.TokenStartIndex != expected)
            return false;
        reader.Skip();
        receipt = (int)expected..(int)reader.BytesConsumed;
        return true;
    }

    internal static ImmutableArray<string> ParseManifest(string manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Length == 0)
            throw new InvalidDataException("A PostgreSQL Process aggregate page manifest cannot be empty.");
        var values = manifest.Split('\n', StringSplitOptions.None);
        var fingerprints = ImmutableArray.CreateBuilder<string>(values.Length);
        foreach (var value in values)
        {
            if (!IsFingerprint(value))
            {
                throw new InvalidDataException(
                    $"The PostgreSQL Process aggregate page manifest contains invalid fingerprint '{value}'.");
            }
            fingerprints.Add(value);
        }
        return fingerprints.MoveToImmutable();
    }

    internal static string Fingerprint(ReadOnlySpan<byte> content) =>
        $"{FingerprintPrefix}{Convert.ToHexStringLower(SHA256.HashData(content))}";

    static int NextPageLength(
        ReadOnlySpan<byte> content,
        int offset,
        PostgresProcessDurableStoreOptions options)
    {
        var remaining = content.Length - offset;
        if (remaining <= options.MaximumPageBytes)
            return remaining;

        var limit = offset + options.MaximumPageBytes;
        var cursor = offset;
        ulong hash = 0;
        while (cursor < offset + options.MinimumPageBytes)
        {
            hash = Roll(hash, content[cursor]);
            cursor++;
        }
        // Gear's low bits depend only on a short suffix. Repeated JSON field names
        // can miss a low-bit mask for the entire page, forcing fixed-size cuts.
        // Use the high bits and retain a content-derived cut even on a mask miss.
        var threshold = ulong.MaxValue / (uint)options.TargetPageBytes;
        // Limit rescanning to a constant factor even for a very small configured minimum.
        var fallbackStart = offset + options.MaximumPageBytes / 4;
        var bestHash = ulong.MaxValue;
        var boundary = limit;
        while (cursor < limit)
        {
            hash = Roll(hash, content[cursor]);
            cursor++;
            if (hash <= threshold)
                return cursor - offset;
            if (cursor >= fallbackStart && hash < bestHash)
            {
                bestHash = hash;
                boundary = cursor;
            }
        }
        return boundary - offset;
    }

    static ulong Roll(ulong hash, byte value) => unchecked((hash << 1) + Gear[value]);

    static bool IsFingerprint(string value)
    {
        if (!value.StartsWith(FingerprintPrefix, StringComparison.Ordinal)
            || value.Length != FingerprintPrefix.Length + 64)
        {
            return false;
        }
        foreach (var character in value.AsSpan(FingerprintPrefix.Length))
        {
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                return false;
        }
        return true;
    }

    static void RequireAggregateBound(long byteCount, PostgresProcessDurableStoreOptions options)
    {
        if (options.MaximumAggregateBytes is { } maximum && byteCount > maximum)
        {
            throw new InvalidOperationException(
                $"The Process durable-store aggregate requires {byteCount} UTF-8 bytes, exceeding the configured reconstruction maximum of {maximum} bytes.");
        }
    }

    static ulong[] CreateGear()
    {
        var values = new ulong[256];
        for (var index = 0; index < values.Length; index++)
        {
            var value = unchecked((ulong)index + 0x9e3779b97f4a7c15UL);
            value = unchecked((value ^ (value >> 30)) * 0xbf58476d1ce4e5b9UL);
            value = unchecked((value ^ (value >> 27)) * 0x94d049bb133111ebUL);
            values[index] = value ^ (value >> 31);
        }
        return values;
    }
}

internal sealed record PostgresProcessDurablePage(
    string Fingerprint,
    ImmutableArray<byte> Content);

internal sealed record PostgresProcessDurablePagedAggregate(
    string AggregateFingerprint,
    int AggregateBytes,
    string Manifest,
    ImmutableArray<PostgresProcessDurablePage> Pages,
    bool IsTerminal);
