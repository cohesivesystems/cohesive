using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Cohesive.Storage.Materialization;
using Xunit.Abstractions;

namespace Cohesive.Tests.Storage;

public sealed class PartitionedMigrationTests(ITestOutputHelper output)
{
    static readonly MigrationRun Run = new("mapping", "plan", "cut", new("candidate"));

    [Fact]
    public async Task Complete_scope_matches_in_reverse_order_and_covers_all_buckets()
    {
        using var verifier = new PartitionedMigration(Run);
        var keys = Enumerable.Range(0, 100_000).Select(i => i.ToString());
        var baseline = GC.GetTotalMemory(true);
        long peak = baseline;
        using var sampler = new Timer(_ => Interlocked.Exchange(ref peak, Math.Max(peak, GC.GetTotalMemory(false))), null, 0, 10);
        var clock = Stopwatch.StartNew();
        var padding = Environment.GetEnvironmentVariable("COHESIVE_MIGRATION_SCALE") == "1" ? 4089 : 0;
        var result = await verifier.VerifyAsync(Rows(keys, padding), Rows(keys.Reverse(), padding));
        output.WriteLine($"100000 roots in {clock.Elapsed.TotalSeconds:F2}s, sampled managed growth {peak - baseline} bytes");
        Assert.Equal(Run, result.Run);
        Assert.Equal(256, result.Buckets.Length);
        Assert.Equal(100_000, result.Buckets.Sum(bucket => bucket.Count));
        Assert.True(clock.Elapsed < TimeSpan.FromMinutes(15));
        // The process-wide allocation gate requires an isolated qualification run.
        if (padding > 0) Assert.True(peak - baseline < 256L * 1024 * 1024);
    }

    [Fact]
    public async Task Skew_forces_multiple_merge_passes_and_detects_duplicates_across_runs()
    {
        var keys = Enumerable.Range(0, int.MaxValue).Select(i => i.ToString())
            .Where(key => SHA256.HashData(Encoding.UTF8.GetBytes(key))[0] == 42).Take(150).ToArray();
        using var verifier = new PartitionedMigration(Run, bufferBytes: 32768);
        var result = await verifier.VerifyAsync(Rows(keys, 3500), Rows(keys.Reverse(), 3500));
        Assert.Equal(150, result.Buckets[42].Count);
        Assert.Equal(255, result.Buckets.Count(bucket => bucket.Count == 0));
        using var duplicate = new PartitionedMigration(Run, bufferBytes: 32768);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            duplicate.VerifyAsync(Rows(keys, 3500), Rows(keys.Append(keys[0]), 3500)));
    }

    [Fact]
    public async Task Interrupted_comparison_resumes_from_sealed_streams()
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
        var receipt = await verifier.VerifyAsync(Rows([]), Rows([]), onVerified: bucket => prefixes.Add(bucket.Prefix));
        Assert.Equal(Enumerable.Range(0, 256).Select(i => (byte)i), prefixes);
        Assert.Equal(2, receipt.Buckets.Sum(b => b.Count));
        await Assert.ThrowsAsync<InvalidOperationException>(() => verifier.VerifyAsync(Rows([]), Rows([])));
    }

    [Fact]
    public async Task Failed_scan_is_discarded_and_sealed_reference_is_reused()
    {
        using var verifier = new PartitionedMigration(Run);
        await Assert.ThrowsAsync<IOException>(() => verifier.VerifyAsync(Rows(["a", "b"]), Interrupted()));
        var receipt = await verifier.VerifyAsync(Interrupted(), Rows(["b", "a"]));
        Assert.Equal(2, receipt.Buckets.Sum(bucket => bucket.Count));

        static async IAsyncEnumerable<KeyValuePair<string, ObservationValue>> Interrupted()
        {
            await Task.Yield();
            yield return new("a", ObservationValue.FromString("a"));
            throw new IOException("Interrupted enumeration");
        }
    }

    [Fact]
    public async Task Missing_extra_swapped_and_spill_overflow_each_block_receipts()
    {
        using var missing = new PartitionedMigration(Run);
        await Assert.ThrowsAsync<InvalidOperationException>(() => missing.VerifyAsync(Rows(["a"]), Rows([])));
        using var extra = new PartitionedMigration(Run);
        await Assert.ThrowsAsync<InvalidOperationException>(() => extra.VerifyAsync(Rows([]), Rows(["a"])));
        using var swapped = new PartitionedMigration(Run);
        await Assert.ThrowsAsync<InvalidOperationException>(() => swapped.VerifyAsync(Rows(["a","b"]), Swapped()));
        using var full = new PartitionedMigration(Run, spillLimit: 10);
        await Assert.ThrowsAsync<InvalidOperationException>(() => full.VerifyAsync(Rows(["a"]), Rows(["a"])));

        static async IAsyncEnumerable<KeyValuePair<string, ObservationValue>> Swapped()
        {
            await Task.Yield();
            yield return new("a", ObservationValue.FromString("b"));
            yield return new("b", ObservationValue.FromString("a"));
        }
    }

    static async IAsyncEnumerable<KeyValuePair<string, ObservationValue>> Rows(IEnumerable<string> keys, int padding = 0)
    {
        await Task.Yield();
        var suffix = new string('x', padding);
        foreach (var key in keys)
            yield return new(key, ObservationValue.FromString(key + suffix));
    }
}
