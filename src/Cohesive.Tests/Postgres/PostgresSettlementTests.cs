using Cohesive.Adapters.Postgres;
using Npgsql.Replication.PgOutput.Messages;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresSettlementTests
{
    [Fact]
    public async Task CallerCancellationLeavesStalledReadOwnedUntilItFinishes()
    {
        using var timeout = new CancellationTokenSource();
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
            timeout.Token, callerCancellation: timeout.Token);

        Assert.True(iterator.Started);
        timeout.Cancel();
        try
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => settlement.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(timeout.Token, error.CancellationToken);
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
    public async Task StalledReadPreservesConfirmationOrRequiresBackoff(bool confirmed)
    {
        var read = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var iterator = new PendingIterator(read.Task);
        var settlement = PostgresNpgsqlLogicalReplicationProtocol.RunSettlementStreamAsync(
            new Session(closed), _ => Task.FromResult<IAsyncEnumerator<PgOutputReplicationMessage>>(iterator),
            received: () => iterator.Started,
            sendAndConfirm: _ => confirmed
                ? Task.FromResult(new PostgresLogicalReplicationFeedback(
                    PostgresLogicalReplicationFeedbackDisposition.Confirmed, new(1), new(2)))
                : throw new TimeoutException("Catalog confirmation timed out."),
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
                Assert.Equal(PostgresLogicalReplicationFailureKind.SettlementDrainPending, error.FailureKind);
                Assert.False(error.IsTransient);
                Assert.IsType<TimeoutException>(error.InnerException);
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
