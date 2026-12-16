using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Services;
using Cohesive.Prelude;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Execution;
using Cohesive.Transitions.Authoring;
using Npgsql;

namespace Cohesive.Tests.Postgres;

internal sealed record ImportInput(StagedPosition Position) : IStagedRow;

internal sealed partial class ImportCommands
{
    readonly Transition<StagedImportCursor, StagedPosition, bool> Advance = StagedImportCursor.Advance;

    void Declare()
    {
        Process.Atomic<ImportInput, bool>("Accept", async (process, row) =>
        {
            var accepted = await process.TryTransition(Advance, row.Position.BatchId, row.Position);
            return accepted;
        }, id: "tests/staged-accept");
    }
}

public sealed class StagedImportTests
{
    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task PauseFencesSelectedRowsAndRestartResumesFromDurableProgress()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        string schema = "batch_" + Guid.NewGuid().ToString("N");
        var commands = new ImportCommands();
        var storage = PostgresPersistenceBindings.Define(new("tests"), b =>
            StagedImportCursor.Map(b, "jobs", schema)).Bind(db, authority: "tests");
        PostgresStagedImport<ImportInput> Worker() => new(storage, commands.Accept, new("tests", "local"),
            (_, _) => ValueTask.FromResult(true), TimeSpan.FromSeconds(5), new(schema, "staging"),
            (position, row) =>
            {
                Assert.Equal("payload", row["rate"]);
                return new(position);
            }, 128);
        var command = storage.PrepareAtomic(commands.Accept, new("tests", "local"),
            (_, _) => ValueTask.FromResult(true), TimeSpan.FromSeconds(5));
        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE SCHEMA {schema};
                CREATE TABLE {schema}.staging(batch_id text, ordinal int, rate text DEFAULT 'payload');
                INSERT INTO {schema}.staging VALUES ('a',500),('a',-9),('a',7),('dup',1),('dup',1);
                """);
            await setup.ExecuteNonQueryAsync(ct);
            using var initial = Worker();
            await initial.StartAsync(ct);
            await initial.StopAsync(ct);
            Assert.Null(await initial.StartOrUpdateAsync("missing", 16, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => initial.StartOrUpdateAsync("dup", 16, ct));
            Assert.Null(await initial.StatusAsync("dup", ct));
            Assert.Null(await initial.SetPausedAsync("a", true, ct));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => initial.StartOrUpdateAsync("a", 129, ct));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                initial.StartOrUpdateAsync("a", 16, new CancellationToken(true)));
            Assert.Null(await initial.StatusAsync("a", ct));
            await initial.StartOrUpdateAsync("a", 16, ct);
            var selected = new ImportInput(new("a", 0, -9));
            var paused = await initial.SetPausedAsync("a", true, ct);
            Assert.Equal(new StagedImportStatus("a", "Paused", 0, 3, 16), paused);
            Assert.Equal(paused, await initial.SetPausedAsync("a", true, ct));
            Assert.False((await command.ExecuteAsync(OperationContext.Create(), selected)).RequireResult());
            Assert.Equal(paused, await initial.StatusAsync("a", ct));
            Assert.Equal(paused! with { RowsPerSecond = 128 }, await initial.StartOrUpdateAsync("a", 128, ct));

            // Simulate a lost success response. Replaying the stale selection cannot increment twice.
            await initial.SetPausedAsync("a", false, ct);
            await command.ExecuteAsync(OperationContext.Create(), selected);
            Assert.False((await command.ExecuteAsync(OperationContext.Create(), selected)).RequireResult());
            var stopped = await initial.SetPausedAsync("a", true, ct);
            Assert.Equal(1, stopped!.Imported);
            using var restarted = Worker();
            await restarted.StartAsync(ct);
            try
            {
                Assert.Equal(stopped, await restarted.StatusAsync("a", ct));
                await restarted.SetPausedAsync("a", false, ct);
                while ((await restarted.StatusAsync("a", ct))?.State != "Completed")
                {
                    if (restarted.ExecuteTask!.IsCompleted) await restarted.ExecuteTask;
                    await Task.Delay(20, ct);
                }
                Assert.Equal(new StagedImportStatus("a", "Completed", 3, 3, 128),
                    await restarted.SetPausedAsync("a", true, ct));
                await using var last = db.CreateCommand($"SELECT last_ordinal FROM {schema}.jobs");
                Assert.Equal(500, await last.ExecuteScalarAsync(ct));
            }
            finally
            {
                await restarted.StopAsync(ct);
            }
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
