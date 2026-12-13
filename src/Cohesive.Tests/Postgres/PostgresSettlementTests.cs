using Cohesive.Adapters.Postgres;
using Npgsql;
using Npgsql.Replication.PgOutput.Messages;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresSettlementTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StalledReadDistinguishesCallerCancellationFromConfirmationTimeout(bool cancelCaller)
    {
        using var caller = new CancellationTokenSource();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        var read = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var iterator = new PendingIterator(read.Task);
        var settlement = PostgresNpgsqlLogicalReplicationProtocol.RunSettlementStreamAsync(
            new Session(closed), token =>
            {
                iterator.Token = token;
                return Task.FromResult<IAsyncEnumerator<PgOutputReplicationMessage>>(iterator);
            },
            received: () => false,
            sendAndConfirm: _ => throw new InvalidOperationException("Unexpected feedback."),
            pollInterval: TimeSpan.FromMinutes(1), drainTimeout: TimeSpan.FromMilliseconds(50),
            timeout.Token, callerCancellation: caller.Token);

        Assert.True(iterator.Started);
        if (cancelCaller) caller.Cancel();
        else timeout.Cancel();
        try
        {
            if (cancelCaller)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => settlement.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                var error = await Assert.ThrowsAsync<PostgresLogicalReplicationProtocolException>(
                    () => settlement.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(PostgresLogicalReplicationFailureKind.SettlementUnconfirmed, error.FailureKind);
                Assert.True(error.IsTransient);
                Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
            }
            Assert.True(iterator.Token.IsCancellationRequested);
            Assert.False(iterator.Disposed);
            Assert.False(closed.Task.IsCompleted);
        }
        finally
        {
            read.SetException(new IOException("Late read failure"));
        }
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(iterator.Disposed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StalledReadPreservesConfirmationOrOriginalFailure(bool confirmed)
    {
        var read = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var iterator = new PendingIterator(read.Task);
        var original = new PostgresLogicalReplicationProtocolException(
            PostgresLogicalReplicationFailureKind.SettlementUnconfirmed, true, "tests/confirmation");
        var settlement = PostgresNpgsqlLogicalReplicationProtocol.RunSettlementStreamAsync(
            new Session(closed), _ => Task.FromResult<IAsyncEnumerator<PgOutputReplicationMessage>>(iterator),
            received: () => iterator.Started,
            sendAndConfirm: _ => confirmed
                ? Task.FromResult(new PostgresLogicalReplicationFeedback(
                    PostgresLogicalReplicationFeedbackDisposition.Confirmed, new(1), new(2)))
                : throw original,
            pollInterval: TimeSpan.FromMilliseconds(1), drainTimeout: TimeSpan.FromMilliseconds(50),
            CancellationToken.None);

        try
        {
            if (confirmed)
            {
                var result = await settlement.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(PostgresLogicalReplicationFeedbackDisposition.Confirmed, result.Disposition);
                Assert.Equal(2UL, result.ConfirmedPosition.Value);
            }
            else
            {
                var error = await Assert.ThrowsAsync<PostgresLogicalReplicationProtocolException>(
                    () => settlement.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Same(original, error);
                Assert.True(error.IsTransient);
            }
            Assert.False(closed.Task.IsCompleted);
        }
        finally
        {
            read.SetResult(false);
        }
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(iterator.Disposed);
    }

    [Theory]
    [InlineData("read/provider")]
    [InlineData("settle/provider")]
    public void SlotInUseIsRetryableOnlyForReplicationStreams(string operation)
    {
        var busy = new PostgresException("slot active", "ERROR", "ERROR", PostgresErrorCodes.ObjectInUse);
        var failure = PostgresNpgsqlLogicalReplicationProtocol.ProviderFailure(operation, busy);
        Assert.Equal(PostgresLogicalReplicationFailureKind.SlotBusy, failure.FailureKind);
        Assert.True(failure.IsTransient);
        Assert.Same(busy, failure.InnerException);
        Assert.NotEqual(PostgresLogicalReplicationFailureKind.SlotBusy,
            PostgresNpgsqlLogicalReplicationProtocol.ProviderFailure("snapshot/export/provider", busy).FailureKind);
    }

    [Fact]
    public void SettlementDrainTimeoutIsBoundedAndConfigurable()
    {
        var policy = PostgresLogicalReplicationSourcePolicy.Default;
        Assert.Equal(TimeSpan.FromSeconds(2), policy.SettlementDrainTimeout);
        var tuned = policy with { SettlementDrainTimeout = TimeSpan.FromMilliseconds(10) };
        Assert.Equal(TimeSpan.FromMilliseconds(10), tuned.SettlementDrainTimeout);
        Assert.Throws<ArgumentOutOfRangeException>(() => policy with { SettlementDrainTimeout = TimeSpan.Zero });
        Assert.Throws<ArgumentOutOfRangeException>(() => policy with { SettlementDrainTimeout = TimeSpan.MaxValue });
    }

    sealed class PendingIterator(Task<bool> read) : IAsyncEnumerator<PgOutputReplicationMessage>
    {
        public CancellationToken Token { get; set; }
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public PgOutputReplicationMessage Current => throw new InvalidOperationException();

        public ValueTask<bool> MoveNextAsync()
        {
            Started = true;
            return new(read);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = read.IsCompleted;
            return ValueTask.CompletedTask;
        }
    }

    sealed class Session(TaskCompletionSource closed) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            closed.SetResult();
            return ValueTask.CompletedTask;
        }
    }
}
