using System.Text.Json;
using Cohesive.Adapters.Postgres;
using Cohesive.Execution;
using Cohesive.Tests.Postgres;
using Npgsql;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Tests.Storage;

public sealed class FieldReconciliationTests
{
    public sealed record Listing(string Id, string Tenant, string Title, string Editor, string Catalog,
        int CatalogVersion, string Vendor, int VendorVersion, string Private);

    static readonly DomainEntity<Listing> Entity = new DomainModelBuilder().Entity<Listing>("sample/listing");
    static readonly Listing Start = new("1", "a", "A", "", "", 0, "A", 900, "secret");
    static readonly FieldReconciliation<Listing, string> Names =
        new FieldReconciliation<Listing, string>("title", "titles/v1", absent: "")
            .PreferOverride("editor", x => x.Title, x => x.Editor)
            .Prefer("catalog", x => x.Catalog, x => x.CatalogVersion)
            .Prefer("vendor", x => x.Vendor, x => x.VendorVersion);

    [Fact]
    public async Task HistoryTracksEqualValuesAndWithdrawalsWithOneCapturePerField()
    {
        var runtime = EntityRuntime.For(Entity).Audit(a => Names.Capture(Names.Capture(a.Field(x => x.Title, name: "alias"))));
        var repo = new InMemoryEntityOutboxRepository(runtime, EntityPartitionKeyPolicy.FromField(nameof(Listing.Tenant)));
        var states = new[] { Start, Start with { Catalog = "A", CatalogVersion = 1 },
            Start with { Catalog = "A", CatalogVersion = 2, Vendor = "B", VendorVersion = 901 },
            Start with { Catalog = "A", CatalogVersion = 2, Editor = "op" },
            Start with { Vendor = "B", VendorVersion = 901 } };
        var context = OperationContext.Create();
        foreach (var state in states) await repo.Upsert(context, state);
        await repo.Upsert(context, states[^1] with { Private = "second secret" });
        Assert.Equal(6, repo.Audit.Policy.Fields.Length);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(await repo.Audit.ReadAsync("a", "1")));
        for (var i = 0; i < states.Length; i++)
        {
            var cut = await ReconciliationSnapshot.ReadAsync(repo.Audit, "a", "1", i);
            Assert.Equal(i, cut!.Revision);
            Assert.Equal(JsonSerializer.Serialize(Names.Resolve(states[i])), JsonSerializer.Serialize(Names.Explain(cut)));
        }
        var first = Names.Explain((await ReconciliationSnapshot.ReadAsync(repo.Audit, "a", "1", 1))!);
        Assert.Equal(new FieldProposal<string>("catalog", "A", 1, null), first.Winner);
        Assert.Equal(new FieldProposal<string>("vendor", "A", 900, null), Assert.Single(first.Alternatives));
        Assert.Equal("source-priority", first.Reason);
        Assert.Equal(["editor", "catalog", "vendor"], first.Priority.ToArray());
        Assert.Equal("op", Names.Resolve(states[3]).Winner!.Actor);
        var latest = await ReconciliationSnapshot.ReadAsync(repo.Audit, "a", "1");
        Assert.Equal(4, latest!.Revision);
        Assert.Equal("only-source", Names.Explain(latest).Reason);
        Assert.Null(await ReconciliationSnapshot.ReadAsync(repo.Audit, "a", "1", -1));
        Assert.Null(await ReconciliationSnapshot.ReadAsync(repo.Audit, "a", "1", 5));
        Assert.Null(await ReconciliationSnapshot.ReadAsync(repo.Audit, "b", "1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ReconciliationSnapshot.ReadAsync(repo.Audit, "a", "1", maximumSnapshots: 2));
    }

    [Fact]
    public void RulesAreImmutableAndMissingProvenanceRemainsUnknown()
    {
        var empty = new FieldReconciliation<Listing, int>("stock", "inventory/v1");
        var added = empty.Prefer("supplier", x => x.CatalogVersion);
        Assert.Throws<InvalidOperationException>(() => empty.Resolve(Start));
        Assert.Equal(0, added.Resolve(Start).Winner!.Value);
        Assert.Throws<ArgumentException>(() => added.Prefer("supplier", x => x.VendorVersion));
        Assert.Throws<ArgumentException>(() => Names.Prefer(" ", x => x.Title));
        Assert.ThrowsAny<ArgumentException>(() => Names.Prefer("invalid", x => x.Title.Length.ToString()));
        Assert.Throws<InvalidOperationException>(() => Names.Resolve(Start with { VendorVersion = -1 }));
        Assert.Null(Names.Resolve(Start with { VendorVersion = 0 }).Winner!.Revision);
        Assert.Equal("absent", Names.Resolve(Start with { Vendor = "" }).Reason);
    }

    [Fact]
    public async Task UncapturedDependenciesCannotSilentlyChangeTheWinner()
    {
        var runtime = EntityRuntime.For(Entity).Audit(a => a.Field(x => x.Title));
        var repo = new InMemoryEntityOutboxRepository(runtime, EntityPartitionKeyPolicy.FromField(nameof(Listing.Tenant)));
        await repo.Upsert(OperationContext.Create(), Start);
        var cut = await ReconciliationSnapshot.ReadAsync(repo.Audit, "a", "1");
        Assert.Throws<InvalidOperationException>(() => Names.Explain(cut!));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task DatabaseEnrollmentAndRollbackPreserveSourceEvidence()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "listing_" + Guid.NewGuid().ToString("N");
        var mapping = PostgresEntityRepositoryMapping.For(Entity).Table("public", table)
            .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant")
            .Column(x => x.Title, "title").Column(x => x.Editor, "editor")
            .Column(x => x.Catalog, "catalog").Column(x => x.CatalogVersion, "catalog_version")
            .Column(x => x.Vendor, "vendor").Column(x => x.VendorVersion, "vendor_version")
            .Column(x => x.Private, "secret").Build();
        var runtime = EntityRuntime.For(Entity).Audit(Names.Capture);
        var bindings = PostgresPersistenceBindings.Define(new("local"), b => b.Entity(runtime, mapping));
        await using var create = db.CreateCommand($"""
            CREATE TABLE {table}(id text,tenant text,title text,editor text,catalog text,catalog_version integer,
              vendor text,vendor_version integer,secret text,observation_version bigint NOT NULL,PRIMARY KEY(tenant,id));
            INSERT INTO {table} VALUES ('1','a','A','','',0,'A',900,'secret',1);
            """);
        await create.ExecuteNonQueryAsync();
        try
        {
            var reader = (await bindings.BindAsync(db, "test")).Audit(Entity);
            await using var edit = db.CreateCommand($"""
                BEGIN;
                UPDATE {table} SET editor='wrong';
                ROLLBACK;
                UPDATE {table} SET catalog='A', catalog_version=1;
                """);
            await edit.ExecuteNonQueryAsync();
            var latest = await ReconciliationSnapshot.ReadAsync(reader, "a", "1");
            Assert.Equal(1, latest!.Revision);
            Assert.Equal("catalog", Names.Explain(latest).Winner!.Source);
            var reopened = (await bindings.BindAsync(db, "test")).Audit(Entity);
            var opening = await ReconciliationSnapshot.ReadAsync(reopened, "a", "1", 0);
            Assert.Equal("vendor", Names.Explain(opening!).Winner!.Source);
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP TABLE IF EXISTS {table}, {table}__audit; DROP FUNCTION IF EXISTS {table}__audit();");
            await cleanup.ExecuteNonQueryAsync();
        }
    }
}
