using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    public sealed record Trip(string Id, string Account);
    public sealed record Buyer(string Id, string Name);
    public sealed record TripSummary(string Id, string? Buyer, IReadOnlyList<Choice> Items);

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RootedPairUsesResolvedTargetsAndBothChangeImages(bool explicitBindings)
    {
        var schema = "pair_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        var trips = RelationQuery.Expression().Rooted<Trip>(t => t.Id);
        var buyer = trips.Optional<Buyer>(t => t.Account);
        var legs = trips.Children<Leg>(l => l.Owner).Where(l => !l.Disabled);
        var sites = legs.Optional<Location>(l => l.Location);
        var labels = trips.Optional<LabelOverride>()
            .On(buyer, b => b.Id, o => o.Owner)
            .On(sites, s => s.Id, o => o.Location)
            .For(legs, l => l.Id);
        var plan = trips.Project<TripSummary>().Identity(t => t.Id)
            .Field(t => t.Buyer, buyer, b => b.Name)
            .Collection(t => t.Items, legs, l => l.Id, i => i.Id,
                child => child.Field(i => i.Label, labels, sites, (l, s) => l.Label ?? s.Label))
            .BuildRelation(new("Trips"));
        var wrong = PostgresRootedView.ForIndexedSources<Trip>(sql, "trips", 2)
            .Table<Leg>("legs", l => l.Id).Input<Buyer>("buyers")
            .Input<LabelOverride>("labels").Input<Location>("sites");
        Assert.Contains("owner", Assert.Throws<ArgumentException>(() =>
            wrong.Open("wrong", plan, d => d.Id)).Message);
        try
        {
            await Execute($"""
                create schema {schema};
                create table {schema}.trips(id text collate "C" primary key, account text);
                create table {schema}.buyers(id text primary key, name text);
                create table {schema}.legs(id text primary key, owner text, location text, disabled bool);
                create table {schema}.labels(owner text, location text, label text, primary key(owner, location));
                insert into {schema}.trips values ('a','c'),('b','d');
                insert into {schema}.buyers values ('c','one');
                insert into {schema}.legs values ('1','a','p',false),('2','b','p',false),('3','a','q',true);
                insert into {schema}.labels values ('c','p','');
                """);
            Task<Location[]> ReadSites(IReadOnlyList<string> keys, int take, CancellationToken token)
            {
                Assert.Equal(["p"], keys);
                Assert.Equal(3, take);
                return Task.FromResult<Location[]>([new("p", "Dock")]);
            }

            PostgresRootedView<Trip, TripSummary> Open()
            {
                var tables = PostgresRootedView.For<Trip>(sql, "trips", r => r.Id, new(2, 2, 32), schema);
                if (explicitBindings)
                    tables.Table<Leg>("legs", l => l.Owner).Table<Buyer>("buyers", b => b.Id)
                        .Table<LabelOverride>("labels", l => l.Owner).Bind<Location>(ReadSites);
                else
                    tables.Input<Leg>("legs").Input<Buyer>("buyers").Input<LabelOverride>("labels")
                        .Input<Location>("sites", (name, key) =>
                        {
                            Assert.Equal("sites", name);
                            Assert.Equal("p", key.Compile()(new Location("p", "Dock")));
                            return ReadSites;
                        });
                return tables.Open("trips", plan, d => d.Id);
            }

            var view = Open();
            await view.InitializeAsync();
            await view.BackfillAsync();
            var reopened = Open();
            Assert.Equal(view.DependencyFingerprint, reopened.DependencyFingerprint);
            view = reopened;
            async Task<string?> Label(string id) => Assert.Single((await view.GetAsync(id))!.Items).Label;
            Assert.Equal("", await Label("a"));
            Assert.Equal("Dock", await Label("b"));
            Assert.Equal(2, await view.ApplyAsync(null, new Location("p", "Dock")));
            var original = new LabelOverride("c", "p", "");
            var moved = original with { Owner = "d" };
            Assert.Equal(0, await view.ApplyAsync(null, moved));
            await Execute($"insert into {schema}.buyers values ('d','two')");
            Assert.Equal(1, await view.ApplyAsync(null, new Buyer("d", "two")));
            await Execute($"update {schema}.labels set owner='d'");
            Assert.Equal(2, await view.ApplyAsync(original, moved));
            Assert.Equal("Dock", await Label("a"));
            Assert.Equal("", await Label("b"));
        }
        finally
        {
            await Execute($"drop schema if exists {schema} cascade");
        }
    }

    public sealed record Charge(string Id, string TripId, string Code, bool Active, int Amount);
    public sealed record Rate(string Id, string Region, string Category, int? Amount);
    public sealed record Entry(string Id, string? RateId, int Amount);
    public sealed record Invoice(string Id, IReadOnlyList<Entry> Entries);

    [PostgresFact]
    public async Task RootedPairProjectsSharedTargetIdentityAndNumericFallback()
    {
        var schema = "rates_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        var trips = RelationQuery.Expression().Rooted<Trip>(t => t.Id);
        var charges = trips.Children<Charge>(c => c.TripId).Where(c => c.Active);
        var rates = trips.Optional<Rate>()
            .On(trips.Root, t => t.Account, r => r.Region)
            .On(charges, c => c.Code, r => r.Category)
            .For(charges, c => c.Id);
        var plan = trips.Project<Invoice>().Identity(i => i.Id)
            .Collection(i => i.Entries, charges, c => c.Id, e => e.Id, child =>
            {
                child.Field(e => e.RateId, rates, r => r.Id);
                child.Field(e => e.Amount, rates, charges, (r, c) => r.Amount ?? c.Amount);
            }).BuildRelation(new("Invoices"));
        var external = PostgresRootedView.ForIndexedSources<Trip>(sql, "trips", 1)
            .Input<Charge>("charges").Input<Rate>("rates", (_, _) =>
                throw new InvalidOperationException("A pair cannot use a single-key provider."));
        Assert.Throws<NotSupportedException>(() => external.Open("bad", plan, d => d.Id));
        var callback = PostgresRootedView.ForIndexedSources<Trip>(sql, "trips", 1)
            .Input<Charge>("charges").Bind<Rate>((_, _, _) => throw new InvalidOperationException());
        Assert.Throws<NotSupportedException>(() => callback.Open("bad", plan, d => d.Id));
        try
        {
            await Execute($"""
                create schema {schema};
                create table {schema}.trips(id text collate "C" primary key, account text);
                create table {schema}.charges(id text primary key, trip_id text, code text, active bool, amount int);
                create table {schema}.rates(id text primary key, region text, category text, amount int);
                insert into {schema}.trips values ('a','north');
                insert into {schema}.charges values ('1','a','x',true,3),('2','a','x',true,5),('3','a','y',false,9);
                insert into {schema}.rates values ('free','north','x',0);
                """);
            var view = PostgresRootedView.For<Trip>(sql, "trips", t => t.Id, new(1, 2, 32), schema)
                .Input<Charge>("charges").Input<Rate>("rates").Open("invoices", plan, d => d.Id);
            await view.InitializeAsync();
            await view.BackfillAsync();
            async Task<Entry[]> Rows() => [.. (await view.GetAsync("a"))!.Entries];
            Assert.Equal([new Entry("1","free",0), new Entry("2","free",0)], await Rows());
            await Execute($"update {schema}.rates set amount=null");
            var rate = new Rate("free","north","x",0);
            Assert.Equal(1, await view.ApplyAsync(rate, rate with { Amount = null }));
            Assert.Equal([new Entry("1","free",3), new Entry("2","free",5)], await Rows());
            await Execute($"update {schema}.charges set active=false where id='1'");
            var first = new Charge("1","a","x",true,3);
            Assert.Equal(1, await view.ApplyAsync(first, first with { Active = false }));
            Assert.Equal(new Entry("2","free",5), Assert.Single(await Rows()));
            await Execute($"insert into {schema}.rates values ('duplicate','north','x',8)");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => view.BackfillAsync());
            Assert.Contains("Duplicate lookup key", error.Message);
        }
        finally
        {
            await Execute($"drop schema if exists {schema} cascade");
        }
    }
}
