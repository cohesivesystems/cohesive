using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Execution;
using Cohesive.Integrations;
using Cohesive.Integrations.Authoring;
using Cohesive.Tests.Postgres;
using Npgsql;

namespace Cohesive.Tests.Integrations;

public sealed partial class HttpCursorIngestionTests
{
    sealed class Journal(IIngestionLedger ledger) : IIngestionLedger
    {
        public List<ExecutionDefinitionDocument> Writes { get; } = [];
        public bool LoseReply { get; set; }

        public ValueTask<IngestionLedgerEntry?> ReadAsync(IngestionLedgerAddress address, CancellationToken ct) =>
            ledger.ReadAsync(address, ct);

        public async ValueTask<IngestionLedgerResult> AdvanceAsync(ExecutionDefinitionDocument advance, CancellationToken ct)
        {
            Writes.Add(advance);
            var result = await ledger.AdvanceAsync(advance, ct);
            if (LoseReply) throw new IOException("Lost acknowledgement");
            return result;
        }
    }

    static readonly CursorCommandMigration Upgrade = new(new Echo().Document.Reference, new("2"));

    static HttpCursorIngestion<Page, int> Reader(HttpClient client, IIngestionLedger ledger, string revision,
        CursorCommandMigration? migration = null) =>
        new(Address, client, "/samples", "v1", p => p.Rows, p => p.Next, Publication(new Echo(revision)), ledger)
        { Migration = migration };

    [Fact]
    public async Task OnlyTheDeclaredCommandChangeCanResumeAnExistingFeed()
    {
        var ledger = new Journal(new InMemoryIngestionLedger());
        var source = new Source(new Page([0], "a"), new Page([1], "b"), new Page([], "b"));
        using var client = Client(source);
        var old = Reader(client, ledger, "1");
        await old.PollAsync();
        Assert.Throws<ArgumentException>(() => Reader(client, ledger, "3", Upgrade));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Reader(client, ledger, "2").PollAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Reader(client, ledger, "2",
            new(new Echo("0").Document.Reference, new("2"))).PollAsync());
        var changedEnd = new HttpCursorIngestion<Page, int>(Address, client, "/samples", "v1",
            p => p.Rows, p => p.Next, Publication(new Echo("2")), ledger, CursorEnd.NullCursor) { Migration = Upgrade };
        await Assert.ThrowsAsync<InvalidOperationException>(() => changedEnd.PollAsync());
        Assert.Single(ledger.Writes);
        Assert.Single(source.Paths);
        Assert.Equal(1, await Reader(client, ledger, "2", Upgrade).PollAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => old.PollAsync());
        Assert.Equal(0, await Reader(client, ledger, "2", Upgrade).PollAsync());
        Assert.Equal(["/samples", "/samples?cursor=a", "/samples?cursor=b"], source.Paths);
        Assert.Equal(3, ledger.Writes.Count);
        var migration = ledger.Writes[1].GetDefinition<IngestionLedgerAdvance>();
        Assert.Equal(Upgrade.Previous, migration.Migration!.PreviousCommand);
        Assert.Equal(new IngestionCursorPosition("v1", "a"), migration.Position);
        foreach (var receipt in ledger.Writes.Take(2).ToArray())
            Assert.Equal(IngestionLedgerDisposition.Replayed, (await ledger.AdvanceAsync(receipt, default)).Disposition);
        Assert.Equal(3, (await ledger.ReadAsync(Address, default))!.Revision);
    }

    [Fact]
    public async Task ExhaustedCursorStaysClosedAndControlEntryCannotMoveOrReopenIt()
    {
        using var client = Client(new Source(new Page([0], null)));
        var ledger = new Journal(new InMemoryIngestionLedger());
        HttpCursorIngestion<Page, int> Finite(string revision, CursorCommandMigration? change) =>
            new(Address, client, "/samples", "v1", p => p.Rows, p => p.Next, Publication(new Echo(revision)),
                ledger, CursorEnd.NullCursor) { Migration = change };
        await Finite("1", null).PollAsync();
        var before = await ledger.ReadAsync(Address, default);
        await Finite("2", Upgrade).PollAsync();
        var after = await ledger.ReadAsync(Address, default);
        Assert.Equal(before!.Position, after!.Position);
        Assert.Equal(2, after.Revision);
        var doc = ledger.Writes[1];
        var change = doc.GetDefinition<IngestionLedgerAdvance>();
        foreach (var bad in new[] {
            change with { Position = new IngestionCursorPosition("v1", "reopened") },
            change with { Isolation = new("Id", "Revision", "Reason") }
        })
            Assert.Equal(IngestionLedgerDisposition.Conflict, IngestionLedgerReduction.Evaluate(before, null,
                IngestionLedgerDocuments.Create(bad, doc.Metadata.Provenance)).Disposition);
        Assert.Equal(IngestionLedgerDisposition.Conflict, IngestionLedgerReduction.Evaluate(after, null, doc).Disposition);
        Assert.Equal(IngestionLedgerDisposition.Conflict, IngestionLedgerReduction.Evaluate(null, null, doc).Disposition);
    }

    public sealed record ExtendedPage(int[] Rows, string? Next, string? Extra = null);

    [Fact]
    public async Task PageChangeRequiresBothExactContractPins()
    {
        var ledger = new Journal(new InMemoryIngestionLedger());
        var source = new Source(new Page([0], "a"), new Page([1], "b"));
        using var client = Client(source);
        var old = Reader(client, ledger, "1");
        await old.PollAsync();
        HttpCursorIngestion<ExtendedPage, int> Extended(CursorCommandMigration change) =>
            new(Address, client, "/samples", "v1", p => p.Rows, p => p.Next, Publication(new Echo("2")), ledger)
            { Migration = change };
        static IngestionDefinition Protocol(IntegrationCompilation plan) => plan.Documents
            .Single(d => d.Kind == IngestionDefinitionDocuments.SeparateLedgerKind).GetDefinition<IngestionDefinition>();
        var page = CursorPageUpgrade.Between(Protocol(old.Compile(null)), Protocol(Extended(Upgrade).Compile(null)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Extended(Upgrade).PollAsync());
        foreach (var wrong in new[] { page with { PreviousPublish = page.NextPublish },
                                      page with { NextAcquire = page.PreviousAcquire } })
            await Assert.ThrowsAsync<InvalidOperationException>(() => Extended(Upgrade with { Pages = [wrong] }).PollAsync());
        Assert.Throws<ArgumentException>(() => Extended(Upgrade with { Pages = [page, page] }));
        Assert.Single(source.Paths);
        Assert.Single(ledger.Writes);
        await Extended(Upgrade with { Pages = [page] }).PollAsync();
        Assert.Equal(["/samples", "/samples?cursor=a"], source.Paths);
        Assert.Equal(page, ledger.Writes[1].GetDefinition<IngestionLedgerAdvance>().Migration!.Page);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task LostMigrationAcknowledgementResumesAfterPostgresReopenWithoutRewinding()
    {
        var connection = Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!;
        var source = new Source(new Page([0], "a"), new Page([1], "b"));
        using var client = Client(source);
        ExecutionDefinitionDocument[] writes;
        await using (var db = NpgsqlDataSource.Create(connection))
        {
            await PostgresIngestionLedger.MigrateAsync(db);
            var ledger = new Journal(new PostgresIngestionLedger(db));
            await Reader(client, ledger, "1").PollAsync();
            ledger.LoseReply = true;
            await Assert.ThrowsAsync<IOException>(() => Reader(client, ledger, "2", Upgrade).PollAsync());
            writes = ledger.Writes.ToArray();
            Assert.Equal(2, writes.Length);
            Assert.Single(source.Paths);
        }
        await using var reopened = NpgsqlDataSource.Create(connection);
        var store = new PostgresIngestionLedger(reopened);
        await Reader(client, store, "2", Upgrade).PollAsync();
        Assert.Equal(["/samples", "/samples?cursor=a"], source.Paths);
        foreach (var doc in writes)
            Assert.Equal(IngestionLedgerDisposition.Replayed, (await store.AdvanceAsync(doc, default)).Disposition);
        var current = await store.ReadAsync(Address, default);
        Assert.Equal(3, current!.Revision);
        Assert.Equal(new IngestionCursorPosition("v1", "b"), current.Position);
    }
}
