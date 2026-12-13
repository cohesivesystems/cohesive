using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Cohesive.Model;
using Cohesive.Model.Serialization;

namespace Cohesive.Storage.Materialization;

/// <summary>Full comparison evidence over two exhausted scans at one cut.</summary>
/// <param name="Run">Pinned source, target and mapping.</param>
/// <param name="Buckets">Ordered matching row counts and content digests for every identity bucket.</param>
public sealed record PartitionedMigrationReceipt(MigrationRun Run, ImmutableArray<MigrationBucket> Buckets);

/// <summary>Verified, ordered key and value pairs within a SHA-256 prefix.</summary>
/// <param name="Prefix">First byte of SHA-256 over the exact UTF-8 key.</param>
/// <param name="Count">Matching identity count, including zero.</param>
/// <param name="Digest">SHA-256 of the ordered, framed records.</param>
public sealed record MigrationBucket(byte Prefix, int Count, string Digest);

/// <summary>Disk-backed verification of independent, complete migration streams under exclusive generation ownership.</summary>
/// <remarks>Use one instance per run. Calls are sequential. Keep the source cut and sealed candidate available until disposal.</remarks>
public sealed class PartitionedMigration : IDisposable
{
    const int BucketCount = 256;
    const int FanIn = 8;
    const int MaximumFieldBytes = 4096;
    const int MaximumItems = 100_000;
    static readonly UTF8Encoding Utf8 = new(false, true);
    readonly DirectoryInfo directory;
    readonly MigrationRun run;
    readonly int bufferBytes;
    readonly long spillLimit;
    long used;
    bool disposed;
    int verifying;
    bool complete;
    Manifest? expected;
    Manifest? actual;
    readonly MigrationBucket?[] verified = new MigrationBucket?[BucketCount];

    sealed record Chunk(string Path, long Size, int Count, byte[] Digest);
    sealed record Manifest(List<Chunk>[] Buckets);
    sealed record Entry(string Key, byte[] Value);

    /// <summary>Creates a private temporary workspace for both scans and intermediate merge runs.</summary>
    /// <param name="run">Exact mapping, plan, source cut and immutable generation.</param>
    /// <param name="bufferBytes">Estimated retained record budget per sort run, at least 32 KiB.</param>
    /// <param name="spillLimit">Maximum live file payload in bytes, including intermediate runs.</param>
    /// <exception cref="ArgumentException">The supplied run lacks its required affinity.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A resource bound is invalid.</exception>
    /// <exception cref="IOException">The temporary directory could not be created.</exception>
    public PartitionedMigration(MigrationRun run, int bufferBytes = 32 * 1024 * 1024, long spillLimit = 4L * 1024 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (string.IsNullOrWhiteSpace(run.Cut) || string.IsNullOrWhiteSpace(run.Mapping)
            || string.IsNullOrWhiteSpace(run.Plan) || string.IsNullOrWhiteSpace(run.Generation.Value))
            throw new ArgumentException("A complete migration run identity is required.", nameof(run));
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferBytes, 32768);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(spillLimit);
        this.run = run;
        this.bufferBytes = bufferBytes;
        this.spillLimit = spillLimit;
        directory = Directory.CreateTempSubdirectory("cohesive-parity-");
    }

    /// <summary>Seals complete scans and compares sorted full identities and canonical values. Retry on this instance reuses sealed sides and verified buckets.</summary>
    /// <param name="reference">Complete expected output for the retained cut, throwing on gaps.</param>
    /// <param name="candidate">Entire immutable target generation, including unexpected addresses.</param>
    /// <param name="cancellationToken">Cancels scanning and merge work.</param>
    /// <param name="onVerified">Optional synchronous observer called once for each newly verified bucket.</param>
    /// <returns>Evidence covering every bucket after both scans and all comparisons succeed.</returns>
    /// <exception cref="InvalidOperationException">A bound, spool integrity check, uniqueness or parity check failed.</exception>
    /// <exception cref="IOException">A spool operation failed.</exception>
    /// <exception cref="OperationCanceledException">The scan or comparison was canceled.</exception>
    public async Task<PartitionedMigrationReceipt> VerifyAsync(IAsyncEnumerable<KeyValuePair<string, ObservationValue>> reference,
        IAsyncEnumerable<KeyValuePair<string, ObservationValue>> candidate, CancellationToken cancellationToken = default,
        Action<MigrationBucket>? onVerified = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Interlocked.Exchange(ref verifying, 1) != 0)
            throw new InvalidOperationException("Verification already running.");
        try
        {
            if (complete) throw new InvalidOperationException("A completed verifier cannot accept another scope.");
            var receipt = await CompareAsync(reference, candidate, cancellationToken, onVerified).ConfigureAwait(false);
            complete = true;
            return receipt;
        }
        finally { Volatile.Write(ref verifying, 0); }
    }

    async Task<PartitionedMigrationReceipt> CompareAsync(IAsyncEnumerable<KeyValuePair<string, ObservationValue>> reference,
        IAsyncEnumerable<KeyValuePair<string, ObservationValue>> candidate, CancellationToken cancellationToken,
        Action<MigrationBucket>? onVerified)
    {
        cancellationToken.ThrowIfCancellationRequested();
        expected ??= await Scan(reference, cancellationToken).ConfigureAwait(false);
        actual ??= await Scan(candidate, cancellationToken).ConfigureAwait(false);
        for (var index = 0; index < BucketCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (verified[index] is not null) continue;
            var scratch = new List<Chunk>();
            try
            {
                using var left = Merge(Reduce(expected.Buckets[index], scratch, cancellationToken), cancellationToken).GetEnumerator();
                using var right = Merge(Reduce(actual.Buckets[index], scratch, cancellationToken), cancellationToken).GetEnumerator();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var count = 0;
                while (left.MoveNext())
                {
                    if (!right.MoveNext() || left.Current.Key != right.Current.Key
                        || !left.Current.Value.AsSpan().SequenceEqual(right.Current.Value))
                        throw new InvalidOperationException($"Migration mismatch in bucket {index} at '{left.Current.Key}'.");
                    Append(left.Current, hash);
                    count++;
                }
                if (right.MoveNext()) throw new InvalidOperationException($"Unexpected candidate '{right.Current.Key}'.");
                var bucket = new MigrationBucket((byte)index, count, Convert.ToHexStringLower(hash.GetHashAndReset()));
                verified[index] = bucket;
                onVerified?.Invoke(bucket);
            }
            finally { Remove(scratch); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(run, [.. verified.Select(item => item!)]);
    }

    async Task<Manifest> Scan(IAsyncEnumerable<KeyValuePair<string, ObservationValue>> rows, CancellationToken token)
    {
        var buckets = Enumerable.Range(0, BucketCount).Select(_ => new List<Chunk>()).ToArray();
        var pending = new List<(byte Bucket, Entry Row)>();
        var bytes = 0L;
        var count = 0;
        var buffer = new ArrayBufferWriter<byte>();
        try
        {
            await foreach (var (key, value) in rows.WithCancellation(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                ArgumentException.ThrowIfNullOrWhiteSpace(key);
                if (++count > MaximumItems) throw new InvalidOperationException("Verification scope exceeds 100,000 rows.");
                buffer.Clear();
                CanonicalJsonWriter.WriteCanonicalObservationValue(buffer, value);
                if (buffer.WrittenCount > MaximumFieldBytes || Utf8.GetByteCount(key) > MaximumFieldBytes)
                    throw new InvalidOperationException("Migration key or canonical value exceeds 4 KiB.");
                var footprint = 128 + key.Length * 2 + buffer.WrittenCount;
                if (bytes + footprint > bufferBytes) Flush();
                pending.Add((SHA256.HashData(Utf8.GetBytes(key))[0], new(key, buffer.WrittenSpan.ToArray())));
                bytes += footprint;
            }
            Flush();
            return new(buckets);
        }
        catch
        {
            Remove(buckets.SelectMany(list => list));
            throw;
        }

        void Flush()
        {
            pending.Sort((x, y) => x.Bucket != y.Bucket ? x.Bucket.CompareTo(y.Bucket) : string.CompareOrdinal(x.Row.Key, y.Row.Key));
            for (var start = 0; start < pending.Count;)
            {
                var end = start + 1;
                while (end < pending.Count && pending[end].Bucket == pending[start].Bucket) end++;
                buckets[pending[start].Bucket].Add(Write(pending.Skip(start).Take(end - start).Select(pair => pair.Row), token));
                start = end;
            }
            bytes = 0;
            pending.Clear();
        }
    }

    List<Chunk> Reduce(List<Chunk> chunks, List<Chunk> scratch, CancellationToken token)
    {
        while (chunks.Count > FanIn)
        {
            List<Chunk> next = [];
            foreach (var group in chunks.Chunk(FanIn))
            {
                var merged = Write(Merge(group, token), token);
                scratch.Add(merged);
                next.Add(merged);
            }
            chunks = next;
        }
        return chunks;
    }

    static IEnumerable<Entry> Merge(IEnumerable<Chunk> chunks, CancellationToken token)
    {
        var readers = chunks.Select(chunk => Read(chunk).GetEnumerator()).ToArray();
        try
        {
            var queue = new PriorityQueue<IEnumerator<Entry>, string>(StringComparer.Ordinal);
            foreach (var reader in readers)
                if (reader.MoveNext()) queue.Enqueue(reader, reader.Current.Key);
            string? last = null;
            while (queue.TryDequeue(out var reader, out var key))
            {
                token.ThrowIfCancellationRequested();
                if (last == key) throw new InvalidOperationException($"Duplicate logical identity '{key}'.");
                last = key;
                yield return reader.Current;
                if (reader.MoveNext()) queue.Enqueue(reader, reader.Current.Key);
            }
        }
        finally { foreach (var reader in readers) reader.Dispose(); }
    }

    // Both chunk integrity and comparison receipts hash the same length-delimited bytes.
    static int Append(Entry entry, IncrementalHash hash, Stream? file = null)
    {
        Span<byte> header = stackalloc byte[MaximumFieldBytes + 8];
        var keySize = Utf8.GetBytes(entry.Key, header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header, keySize);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], entry.Value.Length);
        var prefix = header[..(8 + keySize)];
        hash.AppendData(prefix);
        hash.AppendData(entry.Value);
        file?.Write(prefix);
        file?.Write(entry.Value);
        return prefix.Length + entry.Value.Length;
    }

    Chunk Write(IEnumerable<Entry> entries, CancellationToken token)
    {
        var path = Path.Combine(directory.FullName, Path.GetRandomFileName());
        var count = 0;
        long size = 0;
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (8 + Utf8.GetByteCount(entry.Key) + entry.Value.Length > spillLimit - used)
                    throw new InvalidOperationException("Migration spill budget exhausted.");
                var length = Append(entry, hash, file);
                used += length;
                size += length;
                count++;
            }
            return new(path, size, count, hash.GetHashAndReset());
        }
        catch
        {
            File.Delete(path);
            used -= size;
            throw;
        }
    }

    static IEnumerable<Entry> Read(Chunk chunk)
    {
        using var file = File.OpenRead(chunk.Path);
        if (file.Length != chunk.Size || !SHA256.HashData(file).AsSpan().SequenceEqual(chunk.Digest))
            throw new InvalidOperationException("Migration chunk integrity failure.");
        file.Position = 0;
        using var reader = new BinaryReader(file, Utf8);
        for (var i = 0; i < chunk.Count; i++)
        {
            var keyLength = reader.ReadInt32();
            var length = reader.ReadInt32();
            if (keyLength is < 1 or > MaximumFieldBytes || length is < 0 or > MaximumFieldBytes)
                throw new InvalidDataException();
            var key = Utf8.GetString(reader.ReadBytes(keyLength));
            yield return new(key, reader.ReadBytes(length));
        }
    }

    void Remove(IEnumerable<Chunk> chunks)
    {
        foreach (var chunk in chunks)
        {
            File.Delete(chunk.Path);
            used -= chunk.Size;
        }
    }

    /// <summary>Removes this verifier's private spool and invalidates further use.</summary>
    public void Dispose()
    {
        if (disposed) return;
        directory.Delete(recursive: true);
        disposed = true;
    }
}
