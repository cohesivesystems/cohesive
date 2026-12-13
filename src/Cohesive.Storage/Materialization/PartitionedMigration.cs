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

/// <summary>Reason a partitioned verification could not issue evidence.</summary>
public enum MigrationVerificationFailure
{
    /// <summary>The complete sides differ by key or value.</summary>
    Mismatch,
    /// <summary>A scan contains a repeated logical identity.</summary>
    DuplicateIdentity,
    /// <summary>A scan exceeds the row ceiling.</summary>
    RowLimit,
    /// <summary>A key or canonical value exceeds the field ceiling.</summary>
    FieldLimit,
    /// <summary>The next frame would exceed the live spill budget.</summary>
    SpillLimit,
    /// <summary>Spilled data failed framing, length or digest validation.</summary>
    CorruptChunk
}

/// <summary>A classified data, quota or integrity failure during migration verification.</summary>
public sealed class MigrationVerificationException : InvalidOperationException
{
    internal MigrationVerificationException(MigrationVerificationFailure reason, string message, Exception? inner = null)
        : base(message, inner) => Reason = reason;

    /// <summary>Machine-readable failure category independent of the message.</summary>
    public MigrationVerificationFailure Reason { get; }
}

/// <summary>Disk-backed verification of independent, complete migration streams under exclusive generation ownership.</summary>
/// <remarks>Use one instance per run. Calls are sequential. Keep the source cut and sealed candidate available until disposal.</remarks>
public sealed class PartitionedMigration : IDisposable
{
    const int BucketCount = 256;
    const int FanIn = 8;
    const int MaximumFieldBytes = 4096;
    internal const int MaximumItems = 100_000;
    static readonly UTF8Encoding Utf8 = new(false, true);
    const string WorkspacePrefix = "cohesive-parity-";
    internal const string LeaseName = ".cohesive-parity-v1";
    readonly FileStream lease;
    internal DirectoryInfo Workspace { get; }
    readonly MigrationRun run;
    readonly int bufferBytes;
    readonly long spillLimit;
    // Detached files cannot be read again. Drain them before allowing any more spill writes.
    readonly Queue<string> retired = new();
    internal Action<string> DeleteChunk { get; init; } = File.Delete;
    long used;
    internal long PeakSpillBytes { get; private set; }
    internal long ReadBytes { get; private set; }
    bool disposed;
    bool removed;
    readonly Lock lifecycle = new();
    bool busy;
    bool complete;
    Manifest? expected;
    Manifest? actual;
    readonly MigrationBucket?[] verified = new MigrationBucket?[BucketCount];

    sealed record Chunk(string Path, long Size, int Count, byte[] Digest);
    sealed record Manifest(Queue<Chunk>[] Buckets);
    sealed record Entry(string Key, byte[] Value);

    // Stop the streaming canonical writer before retaining an oversized field.
    sealed class FieldBuffer : IBufferWriter<byte>
    {
        readonly byte[] bytes = new byte[MaximumFieldBytes];
        internal int Count { get; private set; }
        internal void Clear() => Count = 0;
        internal byte[] Copy() => bytes[..Count];
        public void Advance(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (count > bytes.Length - Count) throw TooLarge();
            Count += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
            if (Math.Max(sizeHint, 1) > bytes.Length - Count) throw TooLarge();
            return bytes.AsMemory(Count);
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
    }

    static MigrationVerificationException TooLarge() =>
        new(MigrationVerificationFailure.FieldLimit, "Migration key or canonical value exceeds 4 KiB.");

    /// <summary>Creates a private temporary workspace for both scans and intermediate merge runs.</summary>
    /// <param name="run">Exact mapping, plan, source cut and immutable generation.</param>
    /// <param name="bufferBytes">Estimated retained record budget per sort run, at least 32 KiB.</param>
    /// <param name="spillLimit">Maximum live file payload in bytes, including intermediate runs.</param>
    /// <exception cref="ArgumentNullException">The supplied run is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A resource bound is invalid.</exception>
    /// <exception cref="IOException">The temporary directory could not be created.</exception>
    public PartitionedMigration(MigrationRun run, int bufferBytes = 32 * 1024 * 1024, long spillLimit = 4L * 1024 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferBytes, 32768);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(spillLimit);
        this.run = run;
        this.bufferBytes = bufferBytes;
        this.spillLimit = spillLimit;
        Workspace = Directory.CreateTempSubdirectory(WorkspacePrefix);
        try { lease = new(Path.Combine(Workspace.FullName, LeaseName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None); }
        catch
        {
            Workspace.Delete();
            throw;
        }
    }

    /// <summary>Seals complete scans and compares sorted full identities and canonical values. Use ResumeAsync after the reference seals.</summary>
    /// <param name="reference">Complete expected output for the retained cut, throwing on gaps.</param>
    /// <param name="candidate">Entire immutable target generation, including unexpected addresses.</param>
    /// <param name="cancellationToken">Cancels scanning and merge work.</param>
    /// <param name="onVerified">Optional synchronous observer called once for each newly verified bucket.</param>
    /// <returns>Evidence covering every bucket after both scans and all comparisons succeed.</returns>
    /// <exception cref="MigrationVerificationException">A data, quota or chunk integrity check failed.</exception>
    /// <exception cref="InvalidOperationException">The verifier is busy or the reference is already sealed.</exception>
    /// <exception cref="ObjectDisposedException">The verifier is closed.</exception>
    /// <exception cref="ArgumentException">A stream is null or a key is blank or invalid Unicode.</exception>
    /// <exception cref="IOException">A spool operation failed.</exception>
    /// <exception cref="OperationCanceledException">The scan or comparison was canceled.</exception>
    public Task<PartitionedMigrationReceipt> VerifyAsync(IAsyncEnumerable<KeyValuePair<string, ObservationValue>> reference,
        IAsyncEnumerable<KeyValuePair<string, ObservationValue>> candidate, CancellationToken cancellationToken = default,
        Action<MigrationBucket>? onVerified = null)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(candidate);
        return ExecuteAsync(reference, candidate, cancellationToken, onVerified);
    }

    /// <summary>Continues this instance's sealed reference and completed buckets at the original cut.</summary>
    /// <param name="candidate">Restart the entire candidate stream only if its scan failed. Omit once sealed.</param>
    /// <param name="cancellationToken">Cancels the remaining scan and comparisons.</param>
    /// <param name="onVerified">Optional observer of newly verified buckets only.</param>
    /// <returns>Evidence for the original scope after all buckets match.</returns>
    /// <exception cref="InvalidOperationException">The verifier is busy, complete, lacks a sealed reference or received the wrong streams.</exception>
    /// <exception cref="ObjectDisposedException">The verifier is closed.</exception>
    /// <exception cref="MigrationVerificationException">A data, quota or chunk integrity check failed.</exception>
    /// <exception cref="ArgumentException">A key is blank or invalid Unicode.</exception>
    /// <exception cref="IOException">A spool operation failed.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public Task<PartitionedMigrationReceipt> ResumeAsync(
        IAsyncEnumerable<KeyValuePair<string, ObservationValue>>? candidate = null,
        CancellationToken cancellationToken = default, Action<MigrationBucket>? onVerified = null) =>
        ExecuteAsync(null, candidate, cancellationToken, onVerified);

    async Task<PartitionedMigrationReceipt> ExecuteAsync(IAsyncEnumerable<KeyValuePair<string, ObservationValue>>? reference,
        IAsyncEnumerable<KeyValuePair<string, ObservationValue>>? candidate, CancellationToken cancellationToken,
        Action<MigrationBucket>? onVerified)
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (busy) throw new InvalidOperationException("Verification already running.");
            busy = true;
        }
        try
        {
            if (complete) throw new InvalidOperationException("A completed verifier cannot accept another scope.");
            if (expected is null ? reference is null : reference is not null)
                throw new InvalidOperationException("Use VerifyAsync before the reference seals and ResumeAsync afterwards.");
            if (actual is null ? candidate is null : candidate is not null)
                throw new InvalidOperationException("Supply the candidate exactly when its scan has not sealed.");
            cancellationToken.ThrowIfCancellationRequested();
            DrainRetired();
            if (reference is not null) expected = await Scan(reference, cancellationToken).ConfigureAwait(false);
            if (candidate is not null) actual = await Scan(candidate, cancellationToken).ConfigureAwait(false);
            var receipt = Compare(expected!, actual!, cancellationToken, onVerified);
            complete = true;
            return receipt;
        }
        finally
        {
            lock (lifecycle)
            {
                busy = false;
                if (disposed) Cleanup();
            }
        }
    }

    PartitionedMigrationReceipt Compare(Manifest reference, Manifest candidate, CancellationToken cancellationToken,
        Action<MigrationBucket>? onVerified)
    {
        for (var index = 0; index < BucketCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (verified[index] is not null) continue;
            var left = reference.Buckets[index];
            var right = candidate.Buckets[index];
            Reduce(left, cancellationToken);
            Reduce(right, cancellationToken);
            var bucket = CompareBucket((byte)index, left, right, cancellationToken);
            verified[index] = bucket;
            Retire(left);
            Retire(right);
            left.Clear();
            right.Clear();
            onVerified?.Invoke(bucket);
            DrainRetired();
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(run, [.. verified.Select(item => item!)]);
    }

    MigrationBucket CompareBucket(byte prefix, Queue<Chunk> reference, Queue<Chunk> candidate, CancellationToken token)
    {
        using var left = Merge(reference, token).GetEnumerator();
        using var right = Merge(candidate, token).GetEnumerator();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var count = 0;
        string? mismatch = null;
        // Exhaust both sides so a corrupt chunk cannot masquerade as a data mismatch.
        while (left.MoveNext())
        {
            if (!right.MoveNext() || left.Current.Key != right.Current.Key
                || !left.Current.Value.AsSpan().SequenceEqual(right.Current.Value))
                mismatch ??= left.Current.Key;
            Append(left.Current, hash);
            count++;
        }
        while (right.MoveNext()) mismatch ??= right.Current.Key;
        if (mismatch is not null)
            throw new MigrationVerificationException(MigrationVerificationFailure.Mismatch,
                $"Migration mismatch in bucket {prefix} near '{mismatch}'.");
        return new(prefix, count, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    async Task<Manifest> Scan(IAsyncEnumerable<KeyValuePair<string, ObservationValue>> rows, CancellationToken token)
    {
        var buckets = Enumerable.Range(0, BucketCount).Select(_ => new Queue<Chunk>()).ToArray();
        var pending = new List<(byte Bucket, Entry Row)>();
        var bytes = 0L;
        var count = 0;
        var buffer = new FieldBuffer();
        try
        {
            await foreach (var (key, value) in rows.WithCancellation(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                ArgumentException.ThrowIfNullOrWhiteSpace(key);
                if (++count > MaximumItems)
                    throw new MigrationVerificationException(MigrationVerificationFailure.RowLimit, $"Verification scope exceeds {MaximumItems} rows.");
                if (Utf8.GetByteCount(key) > MaximumFieldBytes) throw TooLarge();
                buffer.Clear();
                CanonicalJsonWriter.WriteCanonicalObservationValue(buffer, value);
                var footprint = 128 + key.Length * 2 + buffer.Count;
                if (bytes + footprint > bufferBytes) Flush();
                pending.Add((SHA256.HashData(Utf8.GetBytes(key))[0], new(key, buffer.Copy())));
                bytes += footprint;
            }
            Flush();
            return new(buckets);
        }
        catch
        {
            Retire(buckets.SelectMany(list => list));
            TryDrainAfterFailure();
            throw;
        }

        void Flush()
        {
            pending.Sort((x, y) => x.Bucket != y.Bucket ? x.Bucket.CompareTo(y.Bucket) : string.CompareOrdinal(x.Row.Key, y.Row.Key));
            for (var start = 0; start < pending.Count;)
            {
                var end = start + 1;
                while (end < pending.Count && pending[end].Bucket == pending[start].Bucket) end++;
                buckets[pending[start].Bucket].Enqueue(Write(pending.Skip(start).Take(end - start).Select(pair => pair.Row), token));
                start = end;
            }
            bytes = 0;
            pending.Clear();
        }
    }

    void Reduce(Queue<Chunk> chunks, CancellationToken token)
    {
        // Replace only a fully written group. Cancellation leaves a complete retry manifest.
        while (chunks.Count > FanIn)
        {
            var group = chunks.Take(FanIn).ToArray();
            var merged = Write(Merge(group, token), token);
            chunks.Enqueue(merged);
            for (var i = 0; i < group.Length; i++) chunks.Dequeue();
            Retire(group);
            DrainRetired();
        }
    }

    IEnumerable<Entry> Merge(IEnumerable<Chunk> chunks, CancellationToken token)
    {
        var readers = chunks.Select(chunk => Read(chunk).GetEnumerator()).ToArray();
        try
        {
            var queue = new PriorityQueue<IEnumerator<Entry>, string>(StringComparer.Ordinal);
            foreach (var reader in readers)
                if (reader.MoveNext()) queue.Enqueue(reader, reader.Current.Key);
            string? last = null, duplicate = null;
            while (queue.TryDequeue(out var reader, out var key))
            {
                token.ThrowIfCancellationRequested();
                if (last == key) duplicate ??= key;
                last = key;
                yield return reader.Current;
                if (reader.MoveNext()) queue.Enqueue(reader, reader.Current.Key);
            }
            if (duplicate is not null)
                throw new MigrationVerificationException(MigrationVerificationFailure.DuplicateIdentity,
                    $"Duplicate logical identity '{duplicate}'.");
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
        var path = Path.Combine(Workspace.FullName, Path.GetRandomFileName() + ".chunk");
        var count = 0;
        long size = 0;
        var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using var file = output;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (8 + Utf8.GetByteCount(entry.Key) + entry.Value.Length > spillLimit - used)
                    throw new MigrationVerificationException(MigrationVerificationFailure.SpillLimit, "Migration spill budget exhausted.");
                var length = Append(entry, hash, file);
                used += length;
                PeakSpillBytes = Math.Max(PeakSpillBytes, used);
                size += length;
                count++;
            }
            return new(path, size, count, hash.GetHashAndReset());
        }
        catch
        {
            used -= size;
            retired.Enqueue(path);
            TryDrainAfterFailure();
            throw;
        }
    }

    IEnumerable<Entry> Read(Chunk chunk)
    {
        using var file = File.OpenRead(chunk.Path);
        if (file.Length != chunk.Size)
            throw new MigrationVerificationException(MigrationVerificationFailure.CorruptChunk, "Migration chunk size changed.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var i = 0; i < chunk.Count; i++)
            yield return ReadFrame(file, hash, i);
        ReadBytes += file.Position;
        if (file.Position != chunk.Size || !hash.GetHashAndReset().AsSpan().SequenceEqual(chunk.Digest))
            throw new MigrationVerificationException(MigrationVerificationFailure.CorruptChunk, "Migration chunk digest or framing changed.");
    }

    static Entry ReadFrame(FileStream file, IncrementalHash hash, int index)
    {
        try
        {
            Span<byte> header = stackalloc byte[8 + MaximumFieldBytes];
            file.ReadExactly(header[..8]);
            var keyLength = BinaryPrimitives.ReadInt32LittleEndian(header);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            if (keyLength is < 1 or > MaximumFieldBytes || length is < 1 or > MaximumFieldBytes)
                throw new MigrationVerificationException(MigrationVerificationFailure.CorruptChunk,
                    $"Invalid key or value length in migration frame {index}.");
            var key = header.Slice(8, keyLength);
            file.ReadExactly(key);
            var value = new byte[length];
            file.ReadExactly(value);
            hash.AppendData(header[..(8 + keyLength)]);
            hash.AppendData(value);
            return new(Utf8.GetString(key), value);
        }
        catch (Exception error) when (error is EndOfStreamException or DecoderFallbackException)
        {
            throw new MigrationVerificationException(MigrationVerificationFailure.CorruptChunk,
                $"Truncated or invalid UTF-8 migration frame {index}.", error);
        }
    }

    void Retire(IEnumerable<Chunk> chunks)
    {
        foreach (var chunk in chunks)
        {
            used -= chunk.Size;
            retired.Enqueue(chunk.Path);
        }
    }

    void DrainRetired()
    {
        while (retired.TryPeek(out var path))
        {
            DeleteChunk(path);
            retired.Dequeue();
        }
    }

    void TryDrainAfterFailure()
    {
        try { DrainRetired(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Preserve the original failure. The queue still owns the failed path and all later paths.
        }
    }

    /// <summary>Reclaims abandoned versioned workspaces in the current temporary directory at application startup.</summary>
    /// <remarks>Requires a local filesystem with exclusive file sharing. Skips active, inaccessible and unmarked directories.</remarks>
    /// <returns>Number of abandoned workspaces removed.</returns>
    /// <exception cref="IOException">Temporary directory enumeration failed.</exception>
    /// <exception cref="UnauthorizedAccessException">The temporary directory cannot be enumerated.</exception>
    public static int SweepAbandoned() =>
        new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories(WorkspacePrefix + "*").Count(TryReclaim);

    internal static bool TryReclaim(DirectoryInfo directory)
    {
        try
        {
            if (!directory.Name.StartsWith(WorkspacePrefix, StringComparison.Ordinal)
                || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            var marker = Path.Combine(directory.FullName, LeaseName);
            using (new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                if (directory.EnumerateFileSystemInfos().Any(item => item.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    || item is not FileInfo || item.Name != LeaseName && !item.Name.EndsWith(".chunk", StringComparison.Ordinal)))
                    return false;
                foreach (var chunk in directory.EnumerateFiles("*.chunk")) chunk.Delete();
            }
            File.Delete(marker);
            directory.Delete();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Last workspace cleanup error, or null if cleanup has not failed or a retry succeeded.</summary>
    public Exception? CleanupFailure { get; private set; }

    /// <summary>Closes admission immediately and removes the workspace when any active verification exits.</summary>
    /// <remarks>Does not cancel or block an active call. After it finishes, inspect <see cref="CleanupFailure"/>
    /// and call Dispose again to retry failed cleanup. Cleanup never replaces the verification failure.</remarks>
    public void Dispose()
    {
        lock (lifecycle)
        {
            disposed = true;
            if (!busy) Cleanup();
        }
    }

    void Cleanup()
    {
        if (removed) return;
        try
        {
            using (lease)
                foreach (var chunk in Workspace.EnumerateFiles("*.chunk")) chunk.Delete();
            File.Delete(Path.Combine(Workspace.FullName, LeaseName));
            Workspace.Delete();
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            CleanupFailure = error;
            return;
        }
        CleanupFailure = null;
        removed = true;
    }
}
