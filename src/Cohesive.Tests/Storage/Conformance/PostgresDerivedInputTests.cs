using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    [PostgresFact]
    public async Task RootedViewDerivesSharedLookupsAndConditionalPairs()
    {
        var schema = "derived_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string statement) => new NpgsqlCommand(statement, sql).ExecuteNonQueryAsync();

        var graph = new RootedInputs<Load>("1");
        var sites = graph.One<Location>(p => p.Id);
        var legs = graph.Many<Leg>(l => l.Owner, l => l.Disabled);
        var labels = graph.Pair<LabelOverride>(a => a.Owner, a => a.Location);
        var visits = graph.Root.Children(legs, r => r.Id, (_, leg) => leg)
            .Optional(sites, leg => leg.Location, (leg, site) => new { leg, site })
            .Optional(labels, x => (x.leg.Owner, x.site?.Id), (x, label) =>
                new Stop(x.leg.Id, x.leg.Owner, label?.Label ?? x.site?.Label ?? "missing", "code"));
        graph.Supply(visits);
        var requests = new List<string[]>();
        Location[] available = [];
        PostgresRootedView<Load, Route> View() =>
            PostgresRootedView.For<Load>(sql, "loads", r => r.Id, new(2, 2, 32), schema)
                .Input<Leg>("legs").Input<LabelOverride>("labels")
                .Input<Location>("sites", (ids, _, _) =>
                {
                    requests.Add(ids.ToArray());
                    return Task.FromResult(available);
                })
                .Derive(graph).Open("derived", Routes(false), r => r.Id);
        try
        {
            await Execute($"""
                create schema {schema};
                create table {schema}.loads(id text collate "C" primary key);
                create table {schema}.legs(id text primary key, owner text, location text, disabled bool);
                create table {schema}.labels(owner text, location text, label text, primary key(owner, location));
                insert into {schema}.loads values ('a'),('b');
                insert into {schema}.legs values ('1','a','p',false),('2','b','p',false),('3','a','q',true);
                insert into {schema}.labels values ('a','p','west');
                """);
            var view = View();
            Assert.True(view.HandlesChange<Location>());
            Assert.False(view.HandlesChange<Stop>());
            await view.InitializeAsync();
            await view.BackfillAsync();
            Assert.Equal(["p"], Assert.Single(requests));
            var label = new LabelOverride("a", "p", "west");
            Assert.Equal(0, await view.ApplyAsync(null, label));
            available = [new("p", "dock")];
            Assert.Equal(2, await View().ApplyAsync(null, available[0]));
            Assert.Equal("west", Assert.Single((await view.GetAsync("a"))!.Stops).Label);
            Assert.Equal("dock", Assert.Single((await view.GetAsync("b"))!.Stops).Label);
            await Execute($"update {schema}.labels set owner='b'");
            Assert.Equal(2, await view.ApplyAsync(label, label with { Owner = "b" }));
            Assert.Equal("dock", Assert.Single((await view.GetAsync("a"))!.Stops).Label);
            Assert.Equal("west", Assert.Single((await view.GetAsync("b"))!.Stops).Label);
        }
        finally
        {
            await Execute($"drop schema if exists {schema} cascade");
        }
    }
}
