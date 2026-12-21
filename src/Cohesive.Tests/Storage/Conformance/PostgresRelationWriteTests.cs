using Cohesive.Adapters.Postgres;
using Npgsql;
using static Cohesive.Tests.ExecutionKernel.RelationWriteTests;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    [PostgresFact]
    public async Task RelationWritesSerializeCompetingHostsAndRollBackTogether()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable(ConnectionVariable)!);
        await PostgresRelationWriter<Booking, Booking, bool>.InstallAsync(db, token);
        var scope = Guid.NewGuid().ToString("N");
        var first = new PostgresRelationWriter<Booking, Booking, bool>(scope, Plan(), Empty);
        var second = new PostgresRelationWriter<Booking, Booking, bool>(scope, Plan(), Empty);
        await using var left = await db.OpenConnectionAsync(token);
        await using var right = await db.OpenConnectionAsync(token);
        Assert.NotEqual(left.ProcessID, right.ProcessID);
        var input = new Booking("R", 10, 20, true);
        await using (var tx = await left.BeginTransactionAsync(token))
        {
            await first.PutAsync(tx, Rooms, "room", new Room("R", true), token);
            Assert.NotNull((await first.ExecuteAsync(tx, "book", "a", input, new("a"), token)).Accepted);
            await using var competing = await right.BeginTransactionAsync(token);
            var claim = second.ExecuteAsync(competing, "book", "b", input, new("b"), token);
            await using var poll = new NpgsqlCommand("select $1 = any(pg_blocking_pids($2))", left, tx);
            poll.Parameters.AddWithValue(left.ProcessID);
            poll.Parameters.AddWithValue(right.ProcessID);
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (await poll.ExecuteScalarAsync(wait.Token) is not true)
            {
                Assert.False(claim.IsCompleted);
                await Task.Delay(10, wait.Token);
            }
            await tx.CommitAsync(token);
            Assert.Equal("exclusive", (await claim).ViolatedInvariant);
            await competing.CommitAsync(token);
        }
        await using (var tx = await right.BeginTransactionAsync(token))
        {
            Assert.NotNull((await second.ExecuteAsync(tx, "release", "a", Empty, new("free"), token)).Accepted);
            await second.PutAsync(tx, Rooms, "room", new Room("R", false), token);
            await tx.RollbackAsync(token);
        }
        await using (var tx = await left.BeginTransactionAsync(token))
        {
            Assert.Equal("exclusive", (await first.ExecuteAsync(tx, "book", "b", input, new("retry"), token)).ViolatedInvariant);
            Assert.NotNull((await first.ExecuteAsync(tx, "book", "a", input, new("self"), token)).Accepted);
            await first.PutAsync(tx, Rooms, "room", new Room("R", false), token);
            Assert.Equal("enabled", (await first.ExecuteAsync(tx, "book", "a", input, new("revoked"), token)).ViolatedInvariant);
            await tx.CommitAsync(token);
        }
        await using var stale = await right.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        await Assert.ThrowsAsync<ArgumentException>(() => second.ExecuteAsync(stale, "book", "b", input, new("stale"), token));
    }
}
