using Microsoft.Extensions.DependencyInjection;
using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Execution;
using Cohesive.Integrations;
using Cohesive.Model.Serialization;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresIngestionLedgerTests
{
    static NpgsqlDataSource Database() =>
        NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);

    static readonly ExecutionProvenance Origin = new(new("tests", "1"), new("ledger"), DocumentOrigin.Generated);
    static readonly ExecutionDefinitionReference Definition = ExecutionDefinitionDocument.Create(
        new("test.feed"), new("press"), new("1"), new { Source = "events" }, Origin).Reference;
    static IngestionLedgerAddress Address() => new("run/" + Guid.NewGuid(), "a/b", "c", "one");

    static ExecutionDefinitionDocument Page(IngestionLedgerAddress address, string operation, long revision, string? next) =>
        IngestionLedgerDocuments.Create(new(address, Definition, revision, new IngestionCursorPosition("v1", next),
            new(operation, "content/" + operation, "receipt/" + operation)), Origin);

    [Fact]
    public async Task DifferentDataSourcesUsePointReadsEvenWithIdenticalConnectionStrings()
    {
        await using var progress = NpgsqlDataSource.Create("Host=localhost");
        await using var isolation = NpgsqlDataSource.Create("Host=localhost");
        await using var services = new ServiceCollection()
            .AddSingleton<IIngestionLedger>(new PostgresIngestionLedger(progress))
            .AddSingleton<IIngestionIssueStore>(new PostgresIngestionIssueStore(isolation))
            .AddPostgresIngestion().BuildServiceProvider();
        Assert.IsType<CursorCoverageReader>(services.GetRequiredService<ICursorCoverageReader>());
    }

    [Fact]
    public async Task SnapshotReaderValidatesArgumentsBeforeOpeningAConnection()
    {
        var db = NpgsqlDataSource.Create("Host=localhost");
        await using var services = new ServiceCollection().AddSingleton(db).AddPostgresIngestion().BuildServiceProvider();
        var reader = services.GetRequiredService<ICursorCoverageReader>();
        await db.DisposeAsync();
        await Assert.ThrowsAsync<ArgumentNullException>("coverage", async () =>
            await reader.ReadAsync(null!, DateTimeOffset.UnixEpoch, default));
        var manifest = new CursorCoverage(Address(), "v1", [new(null, [new("a", 1, 1)])]);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("asOf", async () =>
            await reader.ReadAsync(manifest, DateTimeOffset.UnixEpoch, default));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ExhaustionCoversTheFinalPageOnlyWhenExplicitInTheManifest()
    {
        await using var db = Database();
        await using var services = new ServiceCollection().AddSingleton(db).AddPostgresIngestion().BuildServiceProvider();
        await services.MigratePostgresIngestionAsync();
        var ledger = services.GetRequiredService<IIngestionLedger>();
        var reader = services.GetRequiredService<ICursorCoverageReader>();
        var address = Address();
        var now = DateTimeOffset.FromUnixTimeSeconds(100);
        var first = new CursorDispatchPage("a", [new("one", 1, 10)]);
        var complete = new CursorCoverage(address, "v1", [first, new(null, [new("two", 2, 20)])]);
        await ledger.AdvanceAsync(Page(address, "first", 0, "a"), default);
        var last = await ledger.AdvanceAsync(Page(address, "last", 1, null), default);
        Assert.Equal(IngestionLedgerDisposition.Advanced, last.Disposition);
        Assert.Equal(new CursorCoverageReport(2, 2, 2, 2, 0, []), await reader.ReadAsync(complete, now, default));
        Assert.Null(await reader.ReadAsync(new(address, "v1", [first]), now, default));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CoverageReadsOnlyCommittedKeysInTheConfiguredScopeAndTracksResolution()
    {
        await using var db = Database();
        await using var services = new ServiceCollection().AddSingleton(db).AddPostgresIngestion().BuildServiceProvider();
        await services.MigratePostgresIngestionAsync();
        var ledger = services.GetRequiredService<IIngestionLedger>();
        var issues = services.GetRequiredService<IIngestionIssueStore>();
        var reader = services.GetRequiredService<ICursorCoverageReader>();
        Assert.IsNotType<CursorCoverageReader>(reader);
        var address = Address();
        var now = DateTimeOffset.FromUnixTimeSeconds(100);
        var manifest = new CursorCoverage(address, "v1", [
            new("zz", [new("same", 1, 10), new("same", 2, 20), new("other", 1, 50)]),
            new("a", [new("same", 2, 55), new("tail", 3, 60)])]);
        var gap = new IngestionIssueKey(address, "same", 2);
        await issues.RecordAsync(gap, "bad", default);
        await issues.RecordAsync(new(address, "tail", 3), "pending", default);
        await issues.RecordAsync(new(address with { Partition = "other" }, "same", 1), "foreign", default);
        var opening = await reader.ReadAsync(manifest, now, default);
        Assert.Equal(0, opening!.Processed);
        await ledger.AdvanceAsync(Page(address, "first", 0, "zz"), default);
        var page = await reader.ReadAsync(manifest, now, default);
        Assert.Equal((3, 2, 1, 80L), (page!.Processed, page.Covered, page.Through, page.LagSeconds));
        Assert.Equal(new CursorCoverageIssue("same", 2, "bad", 80), Assert.Single(page.Unresolved));
        await issues.ResolveAsync(gap, default);
        await issues.RecordAsync(gap, "late", default);
        await ledger.AdvanceAsync(Page(address, "second", 1, "a"), default);
        var latest = await reader.ReadAsync(manifest, now, default);
        Assert.Equal((4, 3, 3, 40L), (latest!.Processed, latest.Covered, latest.Through, latest.LagSeconds));
        Assert.Equal(new CursorCoverageIssue("tail", 3, "pending", 40), Assert.Single(latest.Unresolved));
        var point = await new CursorCoverageReader(ledger, issues).ReadAsync(manifest, now, default);
        Assert.Equal(latest, point);
        await ledger.AdvanceAsync(Page(address, "third", 2, "missing"), default);
        Assert.Null(await reader.ReadAsync(manifest, now, default));
        Assert.Equal(3, (await ledger.ReadAsync(address, default))!.Revision);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task LegacyCursorPinsIsolationAcrossReplacementAndRejectsRemovalOrDrift()
    {
        var address = Address();
        var policy = new IngestionIsolationPolicy("Id", "Revision", "Reason");
        var next = Page(address, "second", 1, "b").GetDefinition<IngestionLedgerAdvance>();
        var pinned = IngestionLedgerDocuments.Create(next with { Isolation = policy }, Origin);
        await using (var db = Database())
        {
            await PostgresIngestionLedger.MigrateAsync(db);
            var store = new PostgresIngestionLedger(db);
            var legacy = Page(address, "first", 0, "a");
            Assert.Equal(IngestionLedgerDisposition.Advanced, (await store.AdvanceAsync(legacy, default)).Disposition);
            Assert.Equal(IngestionLedgerDisposition.Advanced, (await store.AdvanceAsync(pinned, default)).Disposition);
        }

        await using var replacement = Database();
        var reopened = new PostgresIngestionLedger(replacement);
        Assert.Equal(IngestionLedgerDisposition.Replayed, (await reopened.AdvanceAsync(pinned, default)).Disposition);
        var plain = Page(address, "third", 2, "c");
        var changed = IngestionLedgerDocuments.Create(plain.GetDefinition<IngestionLedgerAdvance>() with
            { Isolation = policy with { Key = "OtherId" } }, Origin);
        foreach (var proposal in new[] { plain, changed })
            Assert.Equal(IngestionLedgerDisposition.Conflict, (await reopened.AdvanceAsync(proposal, default)).Disposition);
        Assert.Equal(policy, (await reopened.ReadAsync(address, default))!.Isolation);
    }

    [Fact]
    public void RejectAnEnvelopeThatAliasesAnotherPublicationOrConsumer()
    {
        var page = Page(Address(), "p", 0, "a");
        var content = page.GetDefinition<IngestionLedgerAdvance>();
        foreach (var forged in new[] {
            ExecutionDefinitionDocument.Create(page.Kind, new("other"), page.Reference.RevisionId, content, Origin),
            ExecutionDefinitionDocument.Create(page.Kind, page.Reference.DefinitionId, new("other"), content, Origin)
        })
        {
            Assert.False(IngestionLedgerDocuments.TryRead(forged, out _).IsValid);
            Assert.Throws<InvalidDataException>(() =>
                IngestionLedgerDocuments.ReadCommittedReceipt(ExecutionDefinitionJsonSerializer.Serialize(forged)));
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ReplacementRecoversOldReceiptsAndTerminalProgressAcrossIndependentAddresses()
    {
        var address = Address();
        var first = Page(address, "first", 0, "x/+=漢");
        var end = Page(address, "last", 1, null);
        var reference = new InMemoryIngestionLedger();
        var expected = await reference.AdvanceAsync(first, default);
        await using (var db = Database())
        {
            await PostgresIngestionLedger.MigrateAsync(db);
            var writer = new PostgresIngestionLedger(db);
            Assert.Null(await writer.ReadAsync(address, default));
            Assert.Equal(expected, await writer.AdvanceAsync(first, default));
            Assert.Equal(await reference.AdvanceAsync(end, default), await writer.AdvanceAsync(end, default));
        }
        await using var replacement = Database();
        await PostgresIngestionLedger.MigrateAsync(replacement);
        var reopened = new PostgresIngestionLedger(replacement);
        foreach (var operation in new[] { first, end, Page(address, "first", 0, "wrong"),
            Page(address, "lost", 0, "a"), Page(address, "after-end", 2, "b"),
            Page(address with { Source = "a", Destination = "b/c" }, "first", 0, "a"),
            Page(address with { Flow = address.Flow + "-backfill" }, "first", 0, "b"),
            Page(address with { Partition = "two" }, "first", 0, "c") })
            Assert.Equal(await reference.AdvanceAsync(operation, default), await reopened.AdvanceAsync(operation, default));
        Assert.Equal(await reference.ReadAsync(address, default), await reopened.ReadAsync(address, default));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ConcurrentFirstAdvanceHasOneWinnerAndExactReplays()
    {
        await using var db = Database();
        await PostgresIngestionLedger.MigrateAsync(db);
        var address = Address();
        var pages = new[] { Page(address, "a", 0, "x"), Page(address, "b", 0, "y") };
        var tasks = Enumerable.Range(0, 12).Select(i =>
            new PostgresIngestionLedger(db).AdvanceAsync(pages[i % 2], default).AsTask());
        var results = await Task.WhenAll(tasks);
        var winner = Assert.Single(results, r => r.Disposition == IngestionLedgerDisposition.Advanced);
        Assert.Equal(5, results.Count(r => r.Disposition == IngestionLedgerDisposition.Replayed));
        Assert.Equal(6, results.Count(r => r.Disposition == IngestionLedgerDisposition.Conflict));
        Assert.All(results.Where(r => r.Receipt is not null), r => Assert.Equal(winner.Receipt, r.Receipt));
        Assert.Equal(winner.Receipt!.Entry, await new PostgresIngestionLedger(db).ReadAsync(address, default));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CorruptLogFailsClosed()
    {
        await using var db = Database();
        await PostgresIngestionLedger.MigrateAsync(db);
        var ledger = new PostgresIngestionLedger(db);
        var address = Address();
        var operation = Guid.NewGuid().ToString();
        var page = Page(address, operation, 0, "original");
        await ledger.AdvanceAsync(page, default);
        await using var corrupt = db.CreateCommand("""
            UPDATE public.cohesive_ingestion_receipts SET document = replace(document,'original','changed')
            WHERE publication = convert_to($1,'UTF8')
            """);
        corrupt.Parameters.AddWithValue(operation);
        Assert.Equal(1, await corrupt.ExecuteNonQueryAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => ledger.ReadAsync(address, default).AsTask());
        await Assert.ThrowsAsync<InvalidDataException>(() => ledger.AdvanceAsync(page, default).AsTask());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task IssuesAreScopedAndTerminalAcrossReopen()
    {
        await using var db = Database();
        await PostgresIngestionIssueStore.MigrateAsync(db);
        var address = Address();
        var key = new IngestionIssueKey(address, "meter/2", 3);
        var store = new PostgresIngestionIssueStore(db);
        await store.RecordAsync(key, "invalid", default);
        await store.RecordAsync(key, "later", default);
        Assert.Equal(new IngestionIssue("invalid", false), await store.FindAsync(key, default));
        foreach (var other in new[] { address with { Source = "other" }, address with { Flow = "archive" },
                     address with { Partition = "two" }, address with { Destination = "other" } })
            Assert.Null(await store.FindAsync(new(other, "meter/2", 3), default));
        var neighbor = new IngestionIssueKey(address, "meter/2", 4);
        await store.ResolveAsync(neighbor, default);
        Assert.Null(await store.FindAsync(neighbor, default));
        await store.ResolveAsync(key, default);
        await using var replacement = Database();
        await PostgresIngestionIssueStore.MigrateAsync(replacement);
        var reopened = new PostgresIngestionIssueStore(replacement);
        await reopened.ResolveAsync(key, default);
        await reopened.RecordAsync(key, "again", default);
        Assert.Equal(new IngestionIssue("invalid", true), await reopened.FindAsync(key, default));
    }
}
