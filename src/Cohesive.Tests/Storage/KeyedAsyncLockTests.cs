using Cohesive.Storage;

namespace Cohesive.Tests.Storage;

public sealed class KeyedAsyncLockTests
{
    [Fact]
    public async Task SameKey_WaiterSharesEntryAndRetiresAfterFinalLease()
    {
        var keyedLock = new KeyedAsyncLock<string>();
        using var first = await keyedLock.AcquireAsync("shared");

        var secondAcquisition = keyedLock.AcquireAsync("shared").AsTask();

        Assert.False(secondAcquisition.IsCompleted);
        Assert.Equal(1, keyedLock.RetainedKeyCount);
        Assert.Equal(2, keyedLock.RegisteredLeaseCount);

        first.Dispose();
        using var second = await secondAcquisition;
        Assert.Equal(1, keyedLock.RetainedKeyCount);
        Assert.Equal(1, keyedLock.RegisteredLeaseCount);

        second.Dispose();
        Assert.Equal(0, keyedLock.RetainedKeyCount);
        Assert.Equal(0, keyedLock.RegisteredLeaseCount);
    }

    [Fact]
    public async Task DifferentKeys_AcquireIndependently()
    {
        var keyedLock = new KeyedAsyncLock<string>();
        using var first = await keyedLock.AcquireAsync("first");

        var secondAcquisition = keyedLock.AcquireAsync("second").AsTask();

        Assert.True(secondAcquisition.IsCompletedSuccessfully);
        using var second = await secondAcquisition;
        Assert.Equal(2, keyedLock.RetainedKeyCount);
        Assert.Equal(2, keyedLock.RegisteredLeaseCount);
    }

    [Fact]
    public async Task CancellationBeforeAndAfterQueuing_DoesNotRetainAReference()
    {
        var keyedLock = new KeyedAsyncLock<string>();
        using var alreadyCancelled = new CancellationTokenSource();
        alreadyCancelled.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await keyedLock.AcquireAsync("before", alreadyCancelled.Token));
        Assert.Equal(0, keyedLock.RetainedKeyCount);
        Assert.Equal(0, keyedLock.RegisteredLeaseCount);

        using var holder = await keyedLock.AcquireAsync("after");
        using var queuedCancellation = new CancellationTokenSource();
        var queued = keyedLock.AcquireAsync("after", queuedCancellation.Token).AsTask();
        Assert.Equal(2, keyedLock.RegisteredLeaseCount);

        queuedCancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => queued);
        Assert.Equal(1, keyedLock.RetainedKeyCount);
        Assert.Equal(1, keyedLock.RegisteredLeaseCount);

        holder.Dispose();
        Assert.Equal(0, keyedLock.RetainedKeyCount);
        Assert.Equal(0, keyedLock.RegisteredLeaseCount);
    }

    [Fact]
    public async Task ProtectedActionException_ReleasesAndRetiresEntry()
    {
        var keyedLock = new KeyedAsyncLock<string>();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using var lease = await keyedLock.AcquireAsync("failure");
            throw new InvalidOperationException("expected");
        });

        Assert.Equal(0, keyedLock.RetainedKeyCount);
        Assert.Equal(0, keyedLock.RegisteredLeaseCount);
    }

    [Fact]
    public async Task RetirementAndReacquisition_PreserveSameKeyMutualExclusion()
    {
        var keyedLock = new KeyedAsyncLock<string>();
        var active = 0;
        var maximumActive = 0;

        var workers = Enumerable.Range(0, 8).Select(async _ =>
        {
            for (var iteration = 0; iteration < 250; iteration++)
            {
                using var lease = await keyedLock.AcquireAsync("contended");
                var current = Interlocked.Increment(ref active);
                UpdateMaximum(ref maximumActive, current);
                await Task.Yield();
                Interlocked.Decrement(ref active);
            }
        });

        await Task.WhenAll(workers);

        Assert.Equal(1, maximumActive);
        Assert.Equal(0, active);
        Assert.Equal(0, keyedLock.RetainedKeyCount);
        Assert.Equal(0, keyedLock.RegisteredLeaseCount);
    }

    [Fact]
    public async Task HistoricalHighCardinality_RetainsNoIdleKeys()
    {
        var keyedLock = new KeyedAsyncLock<int>();

        for (var key = 0; key < 10_000; key++)
        {
            using var lease = await keyedLock.AcquireAsync(key);
        }

        Assert.Equal(0, keyedLock.RetainedKeyCount);
        Assert.Equal(0, keyedLock.RegisteredLeaseCount);
    }

    [Fact]
    public async Task CancelledWaiterCannotPassOrConsumeTheOwnersPermit()
    {
        var gate = new KeyedAsyncLock<string>();
        using var owner = await gate.AcquireAsync("stock");
        using var cancellation = new CancellationTokenSource();
        var cancelled = gate.AcquireAsync("stock", cancellation.Token).AsTask();
        var next = gate.AcquireAsync("stock").AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled);
        Assert.False(next.IsCompleted);

        owner.Dispose();
        using var successor = await next.WaitAsync(TimeSpan.FromSeconds(5));
        owner.Dispose();
        var last = gate.AcquireAsync("stock").AsTask();
        Assert.False(last.IsCompleted);
        successor.Dispose();
        (await last.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        Assert.Equal(0, gate.RetainedKeyCount);
        Assert.Equal(0, gate.RegisteredLeaseCount);
    }

    [Fact]
    public async Task AdmissionCoversVersionReadButCannotExcludeExternalUpdates()
    {
        var gate = new KeyedAsyncLock<(string Tenant, string Sku)>();
        var key = ("local", "sku");
        var version = 0;
        using var first = await gate.AcquireAsync(key);
        var queued = Attempt();
        using var other = await gate.AcquireAsync(("other", "sku"));
        Assert.False(queued.IsCompleted);
        version++;
        first.Dispose();
        Assert.True(await queued.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(await Attempt(externalWrite: true));
        Assert.True(await Attempt());
        Assert.Equal(4, version);

        async Task<bool> Attempt(bool externalWrite = false)
        {
            using var lease = await gate.AcquireAsync(key);
            var expected = version;
            if (externalWrite)
                version++;
            return Interlocked.CompareExchange(ref version, expected + 1, expected) == expected;
        }
    }

    static void UpdateMaximum(ref int location, int value)
    {
        var current = Volatile.Read(ref location);
        while (current < value)
        {
            var observed = Interlocked.CompareExchange(ref location, value, current);
            if (observed == current)
            {
                return;
            }
            current = observed;
        }
    }
}
