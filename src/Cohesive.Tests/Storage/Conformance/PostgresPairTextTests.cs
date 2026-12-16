using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    public sealed record Trip(string Id, string Account);
    public sealed record Buyer(string Id, string Name);
    public sealed record TripSummary(string Id, string? Buyer, IReadOnlyList<Choice> Items);

    [PostgresFact]
    public async Task RootedPairUsesResolvedTargetsAndBothChangeImages()
    {
        var schema = "pair_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        var trips = RelationQuery.Expression().Rooted<Trip>(t => t.Id);
        var buyer = trips.Optional<Buyer>(t => t.Account);
        var legs = trips.Children<Leg>(l => l.Owner);
        var sites = trips.Optional<Leg, Location>(legs, l => l.Location);
        var labels = trips.ResolveText(legs, l => l.Id, buyer, sites, s => s.Label,
            new PairText<LabelOverride>(p => p.Owner, p => p.Location, p => p.Label), l => l.Disabled);
        var plan = trips.Project<TripSummary>().Identity(t => t.Id)
            .Field(t => t.Buyer, buyer, b => b.Name)
            .Collection(t => t.Items, legs, l => l.Id, i => i.Id,
                child => child.Field(i => i.Label, labels, l => l.Value))
            .BuildRelation(new("Trips"));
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
            var view = PostgresRootedView.For<Trip>(sql, "trips", r => r.Id, new(2, 2, 32), schema)
                .Input<Leg>("legs").Input<Buyer>("buyers").Input<LabelOverride>("labels")
                .Input<Location>("sites", (keys, _, _) =>
                {
                    Assert.Equal(["p"], keys);
                    return Task.FromResult<Location[]>([new("p", "Dock")]);
                }).Open("trips", plan, d => d.Id);
            await view.InitializeAsync();
            await view.BackfillAsync();
            async Task<string?> Label(string id) => Assert.Single((await view.GetAsync(id))!.Items).Label;
            Assert.Equal("", await Label("a"));
            Assert.Equal("Dock", await Label("b"));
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
}
