using Cohesive.Adapters.Postgres;
using Npgsql;
using static Cohesive.Tests.ExecutionKernel.RelationWriteTests;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    [Fact]
    public async Task RelationWritesRejectNullArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new PostgresRelationWriter<Booking, Booking, bool>("test", null!, Empty));
        await Assert.ThrowsAsync<ArgumentNullException>(() => PostgresRelationWriter<Booking, Booking, bool>.InstallAsync(null!));
        var writer = new PostgresRelationWriter<Booking, Booking, bool>("test", Plan(), Empty);
        await Assert.ThrowsAsync<ArgumentNullException>(() => writer.ExecuteAsync(null!, "book", "a", Empty, new("a")));
        await Assert.ThrowsAsync<ArgumentNullException>(() => writer.PutAsync(null!, Rooms, "1", new Room("R", true)));
    }

    [PostgresFact]
    public async Task RelationWritesValidateCommandAndServerIsolationBeforeLocking()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable(ConnectionVariable)!);
        await using var connection = await db.OpenConnectionAsync();
        var writer = new PostgresRelationWriter<Booking, Booking, bool>(Guid.NewGuid().ToString("N"), Plan(), Empty);
        await using (var valid = await connection.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<KeyNotFoundException>(() => writer.ExecuteAsync(valid, "unknown", "a", Empty, new("bad")));
            await using var locks = new NpgsqlCommand(
                "select count(*) from pg_locks where pid=pg_backend_pid() and locktype='advisory'", connection, valid);
            Assert.Equal(0L, await locks.ExecuteScalarAsync());
            await valid.RollbackAsync();
        }
        await using var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        await using var sql = new NpgsqlCommand("set transaction isolation level repeatable read", connection, tx);
        await sql.ExecuteNonQueryAsync();
        Assert.Equal(System.Data.IsolationLevel.ReadCommitted, tx.IsolationLevel);
        await Assert.ThrowsAsync<ArgumentException>(() => writer.ExecuteAsync(tx, "book", "a", Empty, new("valid")));
        sql.CommandText = "select count(*) from pg_locks where pid=pg_backend_pid() and locktype='advisory'";
        Assert.Equal(0L, await sql.ExecuteScalarAsync());
    }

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
            await WaitForBlock(tx, right, claim);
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

    static async Task WaitForBlock(NpgsqlTransaction blocking, NpgsqlConnection right, Task pending)
    {
        var left = blocking.Connection!;
        await using var poll = new NpgsqlCommand("select $1 = any(pg_blocking_pids($2))", left, blocking);
        poll.Parameters.AddWithValue(left.ProcessID);
        poll.Parameters.AddWithValue(right.ProcessID);
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (await poll.ExecuteScalarAsync(wait.Token) is not true)
        {
            Assert.False(pending.IsCompleted);
            await Task.Delay(10, wait.Token);
        }
    }

    [PostgresFact]
    public async Task RelationWritesAllowIndependentKeysAndProtectMovesAndFacts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable(ConnectionVariable)!);
        await PostgresRelationWriter<Booking, Booking, bool>.InstallAsync(db, token);
        var scope = Guid.NewGuid().ToString("N");
        var writer = new PostgresRelationWriter<Booking, Booking, bool>(scope, Plan(), Empty);
        await using var left = await db.OpenConnectionAsync(token);
        await using var right = await db.OpenConnectionAsync(token);
        var r = new Booking("R", 10, 20, true);
        var s = r with { Room = "S" };
        await using (var seed = await left.BeginTransactionAsync(token))
        {
            await writer.PutAsync(seed, Rooms, "1", new Room("R", true), token);
            await writer.PutAsync(seed, Rooms, "2", new Room("S", true), token);
            await seed.CommitAsync(token);
        }
        await using (var a = await left.BeginTransactionAsync(token))
        {
            Assert.NotNull((await writer.ExecuteAsync(a, "book", "a", r, new("a"), token)).Accepted);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await using var b = await right.BeginTransactionAsync(deadline.Token);
            Assert.NotNull((await writer.ExecuteAsync(b, "book", "b", s with { Start = 20, End = 30 },
                new("b"), deadline.Token)).Accepted);
            await b.CommitAsync(deadline.Token);
            await a.CommitAsync(token);
        }
        await using (var move = await left.BeginTransactionAsync(token))
        {
            Assert.NotNull((await writer.ExecuteAsync(move, "book", "a", s, new("move"), token)).Accepted);
            await using var other = await right.BeginTransactionAsync(token);
            var reuse = writer.ExecuteAsync(other, "book", "c", r, new("reuse"), token);
            await WaitForBlock(move, right, reuse);
            await move.CommitAsync(token);
            Assert.NotNull((await reuse).Accepted);
            await other.CommitAsync(token);
        }
        await using (var change = await left.BeginTransactionAsync(token))
        {
            await writer.PutAsync(change, Rooms, "1", new Room("T", true), token);
            await using var other = await right.BeginTransactionAsync(token);
            var stale = writer.ExecuteAsync(other, "book", "c", r, new("check"), token);
            await WaitForBlock(change, right, stale);
            await change.CommitAsync(token);
            Assert.Equal("enabled", (await stale).ViolatedInvariant);
            Assert.NotNull((await writer.ExecuteAsync(other, "book", "c", r with { Room = "T" },
                new("fresh"), token)).Accepted);
            await other.CommitAsync(token);
        }
    }

    [PostgresFact]
    public async Task RelationWritesProtectMissingSubjectsAndUnindexedScans()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable(ConnectionVariable)!);
        await PostgresRelationWriter<Booking, Booking, bool>.InstallAsync(db, token);
        await using var left = await db.OpenConnectionAsync(token);
        await using var right = await db.OpenConnectionAsync(token);
        foreach (var scan in new[] { false, true })
        {
            var writer = new PostgresRelationWriter<Booking, Booking, bool>(
                Guid.NewGuid().ToString("N"), Plan(scan), Empty);
            await using (var seed = await left.BeginTransactionAsync(token))
            {
                await writer.PutAsync(seed, Rooms, "1", new Room("R", true), token);
                await writer.PutAsync(seed, Rooms, "2", new Room("S", true), token);
                await seed.CommitAsync(token);
            }
            await using var a = await left.BeginTransactionAsync(token);
            await using var b = await right.BeginTransactionAsync(token);
            var input = new Booking("R", 10, 20, true);
            Assert.NotNull((await writer.ExecuteAsync(a, "book", "a", input, new("first"), token)).Accepted);
            // Isolate the identity lock with disjoint rooms, or the scan lock with distinct identities.
            var claim = writer.ExecuteAsync(b, "book", scan ? "b" : "a",
                scan ? input : input with { Room = "S" }, new("second"), token);
            await WaitForBlock(a, right, claim);
            await a.CommitAsync(token);
            var result = await claim;
            if (scan)
                Assert.Equal("exclusive", result.ViolatedInvariant);
            else
            {
                Assert.Equal(input, result.Before);
                Assert.NotNull(result.Accepted);
            }
            await b.CommitAsync(token);
        }
    }
}
