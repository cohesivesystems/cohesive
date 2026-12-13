using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Cohesive.Storage.Materialization;
using Xunit.Abstractions;

namespace Cohesive.Tests.Storage;

public sealed class PartitionedMigrationTests(ITestOutputHelper output)
{
    static readonly MigrationRun Run = new("mapping", "plan", "cut", new("candidate"));
    const int MaximumRows = PartitionedMigration.MaximumItems;

    [Fact]
    public async Task Complete_scope_matches_in_reverse_order_and_covers_all_buckets()
    {
        using var verifier = new PartitionedMigration(Run);
        const int count = 1024;
        var keys = Enumerable.Range(0, count).Select(i => i.ToString());
        var result = await verifier.VerifyAsync(Rows(keys), Rows(keys.Reverse()));
        Assert.Equal(Run, result.Run);
        Assert.Equal(256, result.Buckets.Length);
        Assert.Equal(count, result.Buckets.Sum(bucket => bucket.Count));
    }

    [ScaleFact]
    public async Task Qualify_near_limit_values_in_isolation()
    {
        using var verifier = new PartitionedMigration(Run);
        var keys = Enumerable.Range(0, MaximumRows).Select(i => i.ToString());
        var baseline = GC.GetTotalMemory(true);
        long peak = baseline;
        var clock = Stopwatch.StartNew();
        const int padding = 4089;
        await using (var sampler = new Timer(_ => MigrationMeasurement.RecordPeak(ref peak, GC.GetTotalMemory(false)), null, 0, 10))
        {
            var result = await verifier.VerifyAsync(Rows(keys, padding), Rows(keys.Reverse(), padding));
            Assert.Equal(MaximumRows, result.Buckets.Sum(bucket => bucket.Count));
        }
        var growth = Math.Max(peak, GC.GetTotalMemory(false)) - baseline;
        output.WriteLine($"{MaximumRows} roots in {clock.Elapsed.TotalSeconds:F2}s, sampled managed growth {growth} bytes");
        Assert.True(clock.Elapsed < TimeSpan.FromMinutes(15));
        Assert.True(growth < 256L * 1024 * 1024);
    }

    sealed class ScaleFactAttribute : FactAttribute
    {
        public ScaleFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("COHESIVE_MIGRATION_SCALE") != "1")
                Skip = "Run the scale qualification separately with COHESIVE_MIGRATION_SCALE=1.";
        }
    }

    [Fact]
    public async Task Skew_releases_intermediate_runs_and_detects_duplicates_across_runs()
    {
        var keys = SkewedKeys(650);
        using var verifier = new PartitionedMigration(Run, bufferBytes: 32768, spillLimit: 8 * 1024 * 1024);
        var result = await verifier.VerifyAsync(Rows(keys, 3500), Rows(keys.Reverse(), 3500));
        output.WriteLine($"skew peak={verifier.PeakSpillBytes} read={verifier.ReadBytes}");
        Assert.Equal(650, result.Buckets[42].Count);
        Assert.Equal(255, result.Buckets.Count(bucket => bucket.Count == 0));
        Assert.Empty(verifier.Workspace.EnumerateFiles("*.chunk"));
        using var duplicate = new PartitionedMigration(Run, bufferBytes: 32768);
        await Fails(MigrationVerificationFailure.DuplicateIdentity, () =>
            duplicate.VerifyAsync(Rows(keys, 3500), Rows(keys.Append(keys[0]), 3500)));
    }

    [Fact]
    public async Task Interrupted_comparison_resumes_only_without_replacement_streams()
    {
        using var verifier = new PartitionedMigration(Run);
        using var stop = new CancellationTokenSource();
        var prefixes = new List<byte>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => verifier.VerifyAsync(
            Rows(["first", "last"]), Rows(["last", "first"]), stop.Token, bucket =>
            {
                prefixes.Add(bucket.Prefix);
                if (bucket.Prefix == 79) stop.Cancel();
            }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => verifier.VerifyAsync(Rows([]), Rows([])));
        await Assert.ThrowsAsync<InvalidOperationException>(() => verifier.ResumeAsync(Rows(["other"])));
        var receipt = await verifier.ResumeAsync(onVerified: bucket => prefixes.Add(bucket.Prefix));
        Assert.Equal(Enumerable.Range(0, 256).Select(i => (byte)i), prefixes);
        Assert.Equal(2, receipt.Buckets.Sum(b => b.Count));
        await Assert.ThrowsAsync<InvalidOperationException>(() => verifier.ResumeAsync());
    }

    [Fact]
    public async Task Failed_candidate_scan_requires_only_a_replacement_candidate()
    {
        using var verifier = new PartitionedMigration(Run);
        await Assert.ThrowsAsync<IOException>(() => verifier.VerifyAsync(Rows(["a", "b"]), Interrupted()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => verifier.VerifyAsync(Rows(["other"]), Rows(["other"])));
        await Assert.ThrowsAsync<InvalidOperationException>(() => verifier.ResumeAsync());
        var receipt = await verifier.ResumeAsync(Rows(["b", "a"]));
        Assert.Equal(2, receipt.Buckets.Sum(bucket => bucket.Count));
    }

    [Fact]
    public async Task Failed_reference_scan_requires_fresh_inputs()
    {
        using var verifier = new PartitionedMigration(Run);
        await Assert.ThrowsAsync<IOException>(() => verifier.VerifyAsync(Interrupted(), Rows([])));
        await Assert.ThrowsAsync<InvalidOperationException>(() => verifier.ResumeAsync(Rows([])));
        var receipt = await verifier.VerifyAsync(Rows(["fresh"]), Rows(["fresh"]));
        Assert.Equal(1, receipt.Buckets.Sum(bucket => bucket.Count));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Damaged_length_or_value_is_corruption_instead_of_mismatch(int offset)
    {
        using var verifier = new PartitionedMigration(Run);
        await Assert.ThrowsAsync<IOException>(() => verifier.VerifyAsync(Rows(["a"]), Interrupted()));
        var chunk = Assert.Single(verifier.Workspace.EnumerateFiles("*.chunk"));
        using (var file = chunk.OpenWrite())
        {
            file.Position = offset < 0 ? file.Length + offset : offset;
            file.WriteByte(0);
        }
        await Fails(MigrationVerificationFailure.CorruptChunk, () => verifier.ResumeAsync(Rows(["a"])));
    }

    [Fact]
    public async Task Disposal_from_an_active_callback_defers_cleanup_until_verification_exits()
    {
        using var verifier = new PartitionedMigration(Run);
        await verifier.VerifyAsync(Rows(["a"]), Rows(["a"]), onVerified: bucket =>
        {
            if (bucket.Prefix != 0) return;
            verifier.Dispose();
            Assert.True(Directory.Exists(verifier.Workspace.FullName));
            Assert.False(PartitionedMigration.TryReclaim(verifier.Workspace));
        });
        Assert.False(Directory.Exists(verifier.Workspace.FullName));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => verifier.ResumeAsync());
    }

    [Fact]
    public async Task Failed_write_and_scan_cleanup_preserve_the_original_quota_error()
    {
        var blocked = true;
        var attempts = 0;
        // Each single-character key and JSON string uses 12 framed bytes. The third write fails.
        using var verifier = new PartitionedMigration(Run, spillLimit: 24)
        {
            DeleteChunk = path =>
            {
                attempts++;
                if (blocked) throw new IOException("Injected delete failure.");
                File.Delete(path);
            }
        };
        await Fails(MigrationVerificationFailure.SpillLimit, () =>
            verifier.VerifyAsync(Rows(["a", "b", "c"]), Rows([])));
        Assert.Equal(2, attempts);
        Assert.Equal(3, verifier.Workspace.EnumerateFiles("*.chunk").Count());
        await Assert.ThrowsAsync<IOException>(() => verifier.VerifyAsync(Rows(["a"]), Rows(["a"])));
        blocked = false;
        var result = await verifier.VerifyAsync(Rows(["a"]), Rows(["a"]));
        Assert.Equal(1, result.Buckets.Sum(bucket => bucket.Count));
        Assert.Empty(verifier.Workspace.EnumerateFiles("*.chunk"));
    }

    [Fact]
    public async Task Failed_merge_deletion_retries_without_counting_detached_inputs_twice()
    {
        var keys = SkewedKeys(100);
        var blocked = true;
        using var verifier = new PartitionedMigration(Run, bufferBytes: 32768, spillLimit: 1_000_000)
        {
            DeleteChunk = path =>
            {
                if (blocked) throw new UnauthorizedAccessException("Injected delete failure.");
                File.Delete(path);
            }
        };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            verifier.VerifyAsync(Rows(keys, 3500), Rows(keys.Reverse(), 3500)));
        blocked = false;
        var receipt = await verifier.ResumeAsync();
        Assert.Equal(keys.Length, receipt.Buckets[42].Count);
        Assert.Empty(verifier.Workspace.EnumerateFiles("*.chunk"));
    }

    [Fact]
    public async Task Failed_cleanup_closes_verification_but_allows_cleanup_retry()
    {
        using var verifier = new PartitionedMigration(Run);
        var unexpected = verifier.Workspace.CreateSubdirectory("unexpected");
        try
        {
            verifier.Dispose();
            Assert.IsAssignableFrom<IOException>(verifier.CleanupFailure);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => verifier.VerifyAsync(Rows([]), Rows([])));
        }
        finally { unexpected.Delete(); }
        verifier.Dispose();
        Assert.Null(verifier.CleanupFailure);
        Assert.False(Directory.Exists(verifier.Workspace.FullName));
    }

    [Fact]
    public void Only_an_abandoned_marked_workspace_is_reclaimed()
    {
        var workspace = Directory.CreateTempSubdirectory("cohesive-parity-");
        try
        {
            File.WriteAllText(Path.Combine(workspace.FullName, "orphan.chunk"), "data");
            Assert.False(PartitionedMigration.TryReclaim(workspace));
            File.WriteAllText(Path.Combine(workspace.FullName, PartitionedMigration.LeaseName), "");
            Assert.True(PartitionedMigration.TryReclaim(workspace));
        }
        finally { if (Directory.Exists(workspace.FullName)) workspace.Delete(recursive: true); }
    }

    [Fact]
    public async Task Missing_extra_and_swapped_values_are_parity_failures()
    {
        using var missing = new PartitionedMigration(Run);
        await Fails(MigrationVerificationFailure.Mismatch, () => missing.VerifyAsync(Rows(["a"]), Rows([])));
        using var extra = new PartitionedMigration(Run);
        await Fails(MigrationVerificationFailure.Mismatch, () => extra.VerifyAsync(Rows([]), Rows(["a"])));
        using var swapped = new PartitionedMigration(Run);
        await Fails(MigrationVerificationFailure.Mismatch, () => swapped.VerifyAsync(Rows(["a","b"]), Swapped()));

        static async IAsyncEnumerable<KeyValuePair<string, ObservationValue>> Swapped()
        {
            await Task.Yield();
            yield return new("a", ObservationValue.FromString("b"));
            yield return new("b", ObservationValue.FromString("a"));
        }
    }

    [Fact]
    public async Task Duplicate_reference_is_a_distinct_failure()
    {
        using var verifier = new PartitionedMigration(Run);
        await Fails(MigrationVerificationFailure.DuplicateIdentity, () => verifier.VerifyAsync(Rows(["a","a"]), Rows(["a"])));
    }

    [Fact]
    public async Task Spill_limit_is_a_distinct_failure()
    {
        using var full = new PartitionedMigration(Run, spillLimit: 10);
        await Fails(MigrationVerificationFailure.SpillLimit, () => full.VerifyAsync(Rows(["a"]), Rows(["a"])));
    }

    [ScaleFact]
    public async Task Row_limit_is_a_distinct_failure()
    {
        using var many = new PartitionedMigration(Run);
        await Fails(MigrationVerificationFailure.RowLimit, () =>
            many.VerifyAsync(Rows(Enumerable.Repeat("a", MaximumRows + 1)), Rows([])));
    }

    [Theory]
    [InlineData(4097, 1)]
    [InlineData(1, 4095)]
    [InlineData(1, 1_000_000)]
    public async Task Oversized_key_or_canonical_json_fails_before_spilling(int keyLength, int valueLength)
    {
        using var verifier = new PartitionedMigration(Run);
        await Fails(MigrationVerificationFailure.FieldLimit, () => verifier.VerifyAsync(Oversized(), Rows([])));
        Assert.Equal(0, verifier.PeakSpillBytes);

        async IAsyncEnumerable<KeyValuePair<string, ObservationValue>> Oversized()
        {
            await Task.Yield();
            yield return new(new string('k', keyLength), ObservationValue.FromString(new string('v', valueLength)));
        }
    }

    static string[] SkewedKeys(int count) => [.. Enumerable.Range(0, int.MaxValue).Select(i => i.ToString())
        .Where(key => SHA256.HashData(Encoding.UTF8.GetBytes(key))[0] == 42).Take(count)];

    static async Task Fails(MigrationVerificationFailure reason, Func<Task> action) =>
        Assert.Equal(reason, (await Assert.ThrowsAsync<MigrationVerificationException>(action)).Reason);

    static async IAsyncEnumerable<KeyValuePair<string, ObservationValue>> Interrupted()
    {
        await Task.Yield();
        yield return new("a", ObservationValue.FromString("a"));
        throw new IOException("Interrupted enumeration");
    }

    static async IAsyncEnumerable<KeyValuePair<string, ObservationValue>> Rows(IEnumerable<string> keys, int padding = 0)
    {
        await Task.Yield();
        var suffix = new string('x', padding);
        foreach (var key in keys)
            yield return new(key, ObservationValue.FromString(key + suffix));
    }
}
