using Cohesive.Storage;

namespace Cohesive.Tests.Storage;

public sealed class OptimisticWriteGateTests
{
    [Fact]
    public async Task HandoffIsScopedToOneSuccessorAndOneKey()
    {
        var gate = new OptimisticWriteGate<(string, string), int>();
        var key = ("local", "stock");
        using var first = await gate.AcquireAsync(key);
        Assert.Null(first.PreviousRevision);
        using var other = await gate.AcquireAsync(("other", "stock"));
        Assert.Null(other.PreviousRevision);
        var waiting = gate.AcquireAsync(key).AsTask();
        Assert.False(waiting.IsCompleted);
        first.ReleaseCommitted(0);
        using var next = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, next.PreviousRevision);
        var third = gate.AcquireAsync(key).AsTask();
        Assert.Throws<ObjectDisposedException>(() => first.ReleaseCommitted(9));
        first.Dispose();
        Assert.False(third.IsCompleted);
        next.Dispose();
        using var aborted = await third.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(aborted.PreviousRevision);
        aborted.ReleaseCommitted(7);
        using var fresh = await gate.AcquireAsync(key);
        Assert.Null(fresh.PreviousRevision);
    }

    [Fact]
    public async Task CancellationDoesNotPublishOrSwallowARevision()
    {
        var gate = new OptimisticWriteGate<string, long>();
        using var first = await gate.AcquireAsync("key");
        using var cancel = new CancellationTokenSource();
        var cancelled = gate.AcquireAsync("key", cancel.Token).AsTask();
        var waiting = gate.AcquireAsync("key").AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        first.ReleaseCommitted(42);
        using var next = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(42L, next.PreviousRevision);
    }

    [Fact]
    public async Task ExternalWriteInvalidatesHintAndFailedAttemptPublishesNothing()
    {
        var gate = new OptimisticWriteGate<int, int>();
        using var first = await gate.AcquireAsync(1);
        var waiting = gate.AcquireAsync(1).AsTask();
        var revision = 1;
        first.ReleaseCommitted(revision);
        revision++; // An independent writer commits outside this gate.
        using var next = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        var retry = gate.AcquireAsync(1).AsTask();
        var expected = next.PreviousRevision ?? revision;
        Assert.NotEqual(expected, Interlocked.CompareExchange(ref revision, expected + 1, expected));
        next.Dispose();
        using var last = await retry.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(last.PreviousRevision);
        Assert.Equal(2, revision);
    }
}
