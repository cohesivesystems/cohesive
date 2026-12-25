using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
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
    internal const string Format = "cohesive-postgres-process-pages/content-defined-sha256-v2";
    internal const string PreviousFormat = "cohesive-postgres-process-pages/content-defined-sha256-v1";
    const string FingerprintPrefix = "sha256-v1:";
    internal static int FingerprintLength => FingerprintPrefix.Length + 64;
    static readonly ulong[] Gear = CreateGear();

    internal static PostgresProcessDurablePagedAggregate Page(
        ProcessDurableAggregateDocument aggregate,
        PostgresProcessDurableStoreOptions options,
        bool inline = false)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        ArgumentNullException.ThrowIfNull(options);
        var content = inline ? ProcessDurableStoreV2.Encode(aggregate) : ProcessDurableAggregateJson.Encode(aggregate);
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
            StorageFormat: inline ? PreviousFormat : Format,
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
    sealed record Entry(string Format, byte[] Content, ProcessDurableAggregateDocument Aggregate);
    WeakReference<Entry>? previous;

    internal ProcessDurableAggregateDocument Reconstruct(
        string aggregateFingerprint,
        long aggregateBytes,
        string manifest,
        IReadOnlyDictionary<string, ImmutableArray<byte>> pages,
        PostgresProcessDurableStoreOptions options,
        string storageFormat = Format)
    {
        if (storageFormat is not (Format or PreviousFormat))
            throw new InvalidDataException($"Unsupported PostgreSQL Process storage format '{storageFormat}'.");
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
            && entry.Format == storageFormat && content.AsSpan().SequenceEqual(entry.Content))
        {
            return entry.Aggregate;
        }

        ProcessDurableAggregateDocument aggregate;
        try
        {
            // Evidence with the same fingerprint is shared with the prior revision. Only new evidence is
            // decoded, and the complete result must still encode to exactly these bytes.
            aggregate = storageFormat == PreviousFormat
                ? ProcessDurableStoreV2.DecodeCanonical(content)
                : ProcessDurableAggregateJson.DecodeCanonical(content, entry?.Aggregate);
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
        Volatile.Write(ref previous, new WeakReference<Entry>(new(storageFormat, content, aggregate)));
        return aggregate;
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
            || value.Length != FingerprintLength)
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
    string StorageFormat,
    string AggregateFingerprint,
    int AggregateBytes,
    string Manifest,
    ImmutableArray<PostgresProcessDurablePage> Pages,
    bool IsTerminal);
