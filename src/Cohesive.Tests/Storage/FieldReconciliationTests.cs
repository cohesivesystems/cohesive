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
        int CatalogVersion, string Vendor, int VendorVersion, string Private, string Tier = "", long Issued = 0, string Policy = "");

    static readonly DomainEntity<Listing> Entity = new DomainModelBuilder().Entity<Listing>("sample/listing");
    static readonly Listing Start = new("1", "a", "A", "", "", 0, "A", 900, "secret");
    static readonly FieldReconciliation<Listing, string> Names =
        new FieldReconciliation<Listing, string>("title", "titles/v1", absent: "")
            .PreferOverride("editor", x => x.Title, x => x.Editor)
            .Prefer("catalog", x => x.Catalog, x => x.CatalogVersion)
            .Prefer("vendor", x => x.Vendor, x => x.VendorVersion);

    static readonly FieldReconciliation<Listing, string> Conditional = Names
        .Reprioritize("titles/v2", "editor", "catalog", "vendor")
        .When("catalog", x => x.Tier, "premium", "tier")
        .FreshFor("catalog", x => x.Issued, TimeSpan.FromSeconds(60));

    static readonly FieldReconciliation<Listing, string> Preferred =
        Conditional.Reprioritize("titles/v3", "editor", "vendor", "catalog");
    static readonly FieldPolicies<Listing, string> Policies =
        Conditional.VersionedBy(x => x.Policy, Preferred).LegacyWhen(x => x.Tier, "", Names);

    [Fact]
    public void PreviewDistinguishesMissingFromDefaultAndEqualOverridesFromDifferentActors()
    {
        var absent = new FieldDecision<int>("count", "v1", ["manual"], null, []);
        var present = absent with { Winner = new("manual", 0, null, "first") };
        Assert.True(new FieldPolicyComparison<int>("a", 1, absent, present).ValueChanged);
        Assert.True(new FieldPolicyComparison<int>("a", 1, present, absent).ValueChanged);
        var replacement = present with { Winner = present.Winner! with { Actor = "second" } };
        var change = new FieldPolicyComparison<int>("a", 1, present, replacement);
        Assert.False(change.ValueChanged);
        Assert.True(change.SourceChanged);
    }

    [Fact]
    public async Task PreviewSeparatesValueSourceAndEligibilityChangesAndReplaysAnOldCut()
    {
        var runtime = EntityRuntime.For(Entity).Audit(Policies.Capture);
        var repo = new InMemoryEntityOutboxRepository(runtime, EntityPartitionKeyPolicy.FromField(nameof(Listing.Tenant)));
        var row = Start with { Tier = "premium", Issued = 100, Catalog = "C", CatalogVersion = 20 };
        var rows = new[] { row, row with { Id = "tie", Vendor = "C" }, row with { Id = "locked", Editor = "E" },
            row with { Id = "empty", Vendor = "", Catalog = "" }, row with { Id = "legacy", Tier = "" } };
        var cuts = new List<ReconciliationSnapshot>();
        foreach (var item in rows)
        {
            await repo.Upsert(OperationContext.Create(), item);
            cuts.Add((await ReconciliationSnapshot.ReadAsync(repo.Audit, "a", item.Id))!);
        }
        var time = DateTimeOffset.FromUnixTimeSeconds(159);
        var report = Policies.Preview(Preferred.Rule, time, cuts);
        Assert.Equal(rows.Select(r => r.Id), report.Rows.Select(r => r.Id));
        Assert.Equal((3, 2, 3), (report.Affected, report.ValueChanges, report.SourceChanges));
        Assert.Equal("C", report.Rows[0].Before.Winner!.Value);
        Assert.Equal(900, report.Rows[0].After.Winner!.Revision);
        Assert.False(report.Rows[1].ValueChanged);
        Assert.True(report.Rows[1].SourceChanged);
        Assert.Equal("E", report.Rows[2].After.Winner!.Actor);
        Assert.Null(report.Rows[3].After.Winner);
        Assert.Equal(Names.Rule, report.Rows[4].Before.Rule);
        var expired = Policies.Preview(Preferred.Rule, time.AddSeconds(1), cuts);
        Assert.Equal(1, expired.Affected);
        Assert.Equal("expired", Assert.Single(expired.Rows[0].After.Excluded).Reason);
        await repo.Upsert(OperationContext.Create(), row with { Vendor = "Z" });
        cuts[0] = (await ReconciliationSnapshot.ReadAsync(repo.Audit, "a", row.Id, 0))!;
        Assert.Equal(JsonSerializer.Serialize(report), JsonSerializer.Serialize(Policies.Preview(Preferred.Rule, time, cuts)));
        var latest = await ReconciliationSnapshot.ReadAsync(repo.Audit, "a", row.Id);
        Assert.Equal("Z", Policies.Preview(Preferred.Rule, time, [latest!]).Rows[0].After.Winner!.Value);
        Assert.Equal(1, latest!.Revision);
    }

    [Fact]
    public async Task PreviewRejectsAmbiguousInputsAndValidatesTheTargetForEmptyScopes()
    {
        var now = DateTimeOffset.UnixEpoch;
        Assert.Throws<InvalidOperationException>(() => Policies.Preview("missing", now, []));
        Assert.Empty(Policies.Preview(Preferred.Rule, now, []).Rows);
        var runtime = EntityRuntime.For(Entity).Audit(Policies.Capture);
        var repo = new InMemoryEntityOutboxRepository(runtime, EntityPartitionKeyPolicy.FromField(nameof(Listing.Tenant)));
        await repo.Upsert(OperationContext.Create(), Start);
        await repo.Upsert(OperationContext.Create(), Start with { Tenant = "b", Id = "2" });
        var a = (await ReconciliationSnapshot.ReadAsync(repo.Audit, "a", "1"))!;
        var b = (await ReconciliationSnapshot.ReadAsync(repo.Audit, "b", "2"))!;
        Assert.Throws<ArgumentException>(() => Policies.Preview(Preferred.Rule, now, [a, a]));
        Assert.Throws<ArgumentException>(() => Policies.Preview(Preferred.Rule, now, [a, b]));
        var withoutTier = new InMemoryEntityOutboxRepository(EntityRuntime.For(Entity).Audit(Names.Capture),
            EntityPartitionKeyPolicy.FromField(nameof(Listing.Tenant)));
        await withoutTier.Upsert(OperationContext.Create(), Start);
        var incomplete = await ReconciliationSnapshot.ReadAsync(withoutTier.Audit, "a", "1");
        Assert.Throws<InvalidOperationException>(() => Policies.Preview(Preferred.Rule, now, [incomplete!]));
    }

    [Fact]
    public async Task RecordedPoliciesSurviveReorderAndPreserveTheirOwnRequirements()
    {
        var runtime = EntityRuntime.For(Entity).Audit(Policies.Capture);
        var repo = new InMemoryEntityOutboxRepository(runtime, EntityPartitionKeyPolicy.FromField(nameof(Listing.Tenant)));
        var legacy = Start with { Catalog = "C" };
        var eligible = legacy with { Tier = "premium", Issued = 100 };
        var revised = eligible with { Policy = Preferred.Rule };
        var states = new[] { legacy, eligible, revised, revised with { Vendor = "B" } };
        foreach (var state in states.Append(states[^1])) await repo.Upsert(OperationContext.Create(), state);
        var now = DateTimeOffset.FromUnixTimeSeconds(159);
        string[] winners = ["catalog", "catalog", "vendor", "vendor"];
        string[] ids = ["titles/v1", "titles/v2", "titles/v3", "titles/v3"];
        for (int i = 0; i < states.Length; ++i)
        {
            var historical = await ReconciliationSnapshot.ReadAsync(repo.Audit, "a", "1", i);
            var decision = Policies.Explain(historical!, now);
            Assert.Equal(ids[i], decision.Rule);
            Assert.Equal(winners[i], decision.Winner!.Source);
            Assert.Equal(JsonSerializer.Serialize(Policies.Resolve(states[i], now)), JsonSerializer.Serialize(decision));
        }
        Assert.Null(await ReconciliationSnapshot.ReadAsync(repo.Audit, "a", "1", 4));
        Assert.Equal("editor", Policies.Resolve(revised with { Editor = "user" }, now).Winner!.Source);
        Assert.Equal("catalog", Policies.Resolve(revised with { Vendor = "" }, now).Winner!.Source);
        Assert.Equal("expired", Assert.Single(Policies.Resolve(revised, now.AddSeconds(1)).Excluded).Reason);
        Assert.Equal("tier", Assert.Single(Policies.Resolve(revised with { Tier = "" }, now).Excluded).Reason);
        Assert.Equal("catalog", Assert.Single(Policies.Resolve(revised, now).Alternatives).Source);
    }

    [Fact]
    public async Task InvalidOrUnknownPolicyCannotSilentlyFallBack()
    {
        Assert.Throws<ArgumentException>(() => Names.Reprioritize("other", "catalog", "editor"));
        Assert.Throws<ArgumentException>(() => Names.Reprioritize("other", "catalog", "vendor", "vendor"));
        Assert.Throws<ArgumentException>(() => Names.Reprioritize("other", "catalog", "editor", "typo"));
        Assert.Throws<ArgumentException>(() => Names.Reprioritize(Names.Rule, "editor", "vendor", "catalog"));
        Assert.Throws<ArgumentException>(() => Names.VersionedBy(x => x.Policy, Names));
        Assert.Throws<ArgumentException>(() => Names.VersionedBy(x => x.Policy,
            new FieldReconciliation<Listing, string>("other", "v1").Prefer("catalog", x => x.Catalog)));
        Assert.Throws<ArgumentException>(() => Policies.LegacyWhen(x => x.Tier, "", Names));
        var unknown = Start with { Policy = "titles/V3" };
        Assert.Throws<InvalidOperationException>(() => Policies.Resolve(unknown, DateTimeOffset.UnixEpoch));
        var runtime = EntityRuntime.For(Entity).Audit(Policies.Capture);
        var repo = new InMemoryEntityOutboxRepository(runtime, EntityPartitionKeyPolicy.FromField(nameof(Listing.Tenant)));
        await repo.Upsert(OperationContext.Create(), unknown);
        var cut = await ReconciliationSnapshot.ReadAsync(repo.Audit, "a", "1");
        Assert.Throws<InvalidOperationException>(() => Policies.Explain(cut!, DateTimeOffset.UnixEpoch));
    }

    [Theory]
    [InlineData("premium", 100, 99, "vendor", "not-yet-effective")]
    [InlineData("premium", 100, 100, "catalog", null)]
    [InlineData("premium", 100, 159, "catalog", null)]
    [InlineData("premium", 100, 160, "vendor", "expired")]
    [InlineData("premium", 100, 161, "vendor", "expired")]
    [InlineData("premium", 0, 120, "vendor", "unknown-time")]
    [InlineData("ordinary", 100, 161, "vendor", "tier")]
    public async Task ConditionsUseSourceTimeAndHistoricalFacts(string tier, long issued, long seconds, string winner, string? reason)
    {
        var runtime = EntityRuntime.For(Entity).Audit(Conditional.Capture);
        var repo = new InMemoryEntityOutboxRepository(runtime, EntityPartitionKeyPolicy.FromField(nameof(Listing.Tenant)));
        var item = Start with { Catalog = "C", Issued = issued, Tier = tier };
        var context = OperationContext.Create();
        await repo.Upsert(context, item);
        await repo.Upsert(context, item with { Tier = "other", Issued = 190 });
        var instant = DateTimeOffset.FromUnixTimeSeconds(seconds);
        var initial = await ReconciliationSnapshot.ReadAsync(repo.Audit, "a", "1", 0);
        Assert.Equal(tier, initial!.Value((Listing x) => x.Tier));
        var decision = Conditional.Resolve(item, instant);
        Assert.Equal(JsonSerializer.Serialize(decision), JsonSerializer.Serialize(Conditional.Explain(initial, instant)));
        Assert.Equal(winner, decision.Winner!.Source);
        if (reason is null) Assert.True(decision.Excluded.IsDefault);
        else Assert.Equal(new FieldExclusion("catalog", reason), Assert.Single(decision.Excluded));
        Assert.Equal("editor", Conditional.Resolve(item with { Editor = "worker" }, instant).Winner!.Source);
        Assert.Equal("catalog", Names.Resolve(item).Winner!.Source);
    }

    [Fact]
    public void EligibilityRejectsAmbiguityAndNeverConsultsAmbientTime()
    {
        Assert.Throws<ArgumentException>(() => Names.When("typo", x => x.Tier, "premium", "tier"));
        Assert.Throws<ArgumentException>(() => Conditional.FreshFor("catalog", x => x.Issued, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Names.FreshFor("catalog", x => x.Issued, TimeSpan.FromTicks(1)));
        Assert.Throws<InvalidOperationException>(() => Conditional.Resolve(Start));
        var expired = Start with { Catalog = "C", Vendor = "", Issued = 1, Tier = "premium" };
        Assert.Null(Conditional.Resolve(expired, DateTimeOffset.FromUnixTimeSeconds(61)).Winner);
        Assert.DoesNotContain("Excluded", JsonSerializer.Serialize(Names.Resolve(Start)));
    }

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
            .Column(x => x.Private, "secret").Column(x => x.Tier, "tier").Column(x => x.Issued, "issued")
            .Column(x => x.Policy, "policy").Build();
        var runtime = EntityRuntime.For(Entity).Audit(Names.Capture);
        var bindings = PostgresPersistenceBindings.Define(new("local"), b => b.Entity(runtime, mapping));
        await using var create = db.CreateCommand($"""
            CREATE TABLE {table}(id text,tenant text,title text,editor text,catalog text,catalog_version integer,
              vendor text,vendor_version integer,secret text,tier text,issued bigint,policy text,observation_version bigint NOT NULL,PRIMARY KEY(tenant,id));
            INSERT INTO {table} VALUES ('1','a','A','','',0,'A',900,'secret','',0,'',1);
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

            var extended = PostgresPersistenceBindings.Define(new("local"), b =>
                b.Entity(EntityRuntime.For(Entity).Audit(a => Conditional.Capture(Names.Capture(a))), mapping));
            var previous = Names.Capture(EntityAudit.For(Entity));
            var defaults = new Dictionary<string, object?> { ["Tier"] = "", ["Issued"] = 0L };
            await Assert.ThrowsAsync<InvalidOperationException>(() => extended.BindAsync(db, "test"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => extended.ExtendAuditAsync(db, previous,
                new Dictionary<string, object?>(defaults) { ["Tier"] = "fabricated" }));
            Assert.Single((await reader.ReadAsync("a", "1"))!.Changes);
            Assert.True(await extended.ExtendAuditAsync(db, previous, defaults));
            Assert.False(await extended.ExtendAuditAsync(db, previous, defaults));
            var migrated = (await extended.BindAsync(db, "test")).Audit(Entity);
            var old = await ReconciliationSnapshot.ReadAsync(migrated, "a", "1", 1);
            Assert.Equal("", old!.Value((Listing row) => row.Tier));
            Assert.Equal("catalog", Names.Explain(old).Winner!.Source);
            await using var update = db.CreateCommand($"UPDATE {table} SET tier='premium',issued=100");
            await update.ExecuteNonQueryAsync();
            var revised = await ReconciliationSnapshot.ReadAsync(migrated, "a", "1");
            Assert.Equal(2, revised!.Revision);
            Assert.Equal("catalog", Conditional.Explain(revised, DateTimeOffset.FromUnixTimeSeconds(159)).Winner!.Source);
            Assert.Equal("vendor", Conditional.Explain(revised, DateTimeOffset.FromUnixTimeSeconds(160)).Winner!.Source);

            var before = Conditional.Capture(previous);
            var versioned = PostgresPersistenceBindings.Define(new("local"), b =>
                b.Entity(EntityRuntime.For(Entity).Audit(a => Policies.Capture(Conditional.Capture(Names.Capture(a)))), mapping));
            Assert.True(await versioned.ExtendAuditAsync(db, before, new Dictionary<string, object?> { ["Policy"] = "" }));
            var previewReader = (await versioned.BindAsync(db, "test")).Audit(Entity);
            var cut = (await ReconciliationSnapshot.ReadAsync(previewReader, "a", "1"))!;
            var instant = DateTimeOffset.FromUnixTimeSeconds(159);
            var preview = Policies.Preview(Preferred.Rule, instant, [cut]);
            Assert.Equal((1, 0, 1), (preview.Affected, preview.ValueChanges, preview.SourceChanges));
            Assert.Equal(2, (await ReconciliationSnapshot.ReadAsync(previewReader, "a", "1"))!.Revision);
            await using var rollout = db.CreateCommand($"""
                BEGIN;
                UPDATE {table} SET policy='titles/v3';
                ROLLBACK;
                UPDATE {table} SET policy='titles/v3' WHERE policy='';
                UPDATE {table} SET policy='titles/v3' WHERE policy='';
                """);
            await rollout.ExecuteNonQueryAsync();
            var history = (await versioned.BindAsync(db, "test")).Audit(Entity);
            var prior = await ReconciliationSnapshot.ReadAsync(history, "a", "1", 2);
            var current = await ReconciliationSnapshot.ReadAsync(history, "a", "1");
            Assert.Equal(3, current!.Revision);
            Assert.Equal(JsonSerializer.Serialize(preview.Rows[0].After), JsonSerializer.Serialize(Policies.Explain(current, instant)));
            Assert.Equal("catalog", Policies.Explain(prior!, instant).Winner!.Source);
            Assert.Equal("vendor", Policies.Explain(current, instant).Winner!.Source);
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP TABLE IF EXISTS {table}, {table}__audit; DROP FUNCTION IF EXISTS {table}__audit();");
            await cleanup.ExecuteNonQueryAsync();
        }
    }
}
