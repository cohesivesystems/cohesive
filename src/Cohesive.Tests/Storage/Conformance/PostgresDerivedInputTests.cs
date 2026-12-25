using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Execution;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    public sealed record UnidentifiedStop(string Owner, string Sequence, string Label);

    [Fact]
    public void RootedViewChecksInputsAndTraversalIdentitiesAtOpen()
    {
        using var sql = new NpgsqlConnection();
        var graph = new RootedInputs<Load>("1");
        var legs = graph.Many<Leg>(l => l.Owner);
        graph.Supply(graph.Root.Children(legs, r => r.Id, (_, leg) =>
            new UnidentifiedStop(leg.Owner, leg.Id, leg.Location)));
        var loads = RelationQuery.Expression().Rooted<Load>(l => l.Id);
        var visits = loads.Children<UnidentifiedStop>(s => s.Owner);
        var relation = loads.Project<Route>().Identity(r => r.Id)
            .Collection(r => r.Stops, visits, s => s.Sequence, i => i.Id,
                child => child.Field(i => i.Label, visits, s => s.Label)).BuildRelation(new("Visits"));
        var tables = PostgresRootedView.For<Load>(sql, "loads", r => r.Id, new(2, 3, 20)).Derive(graph);
        Assert.Throws<InvalidOperationException>(() => tables.Compose("2"));
        var missing = Assert.Throws<ArgumentException>(() => tables.Open("view", relation, r => r.Id));
        Assert.Contains(nameof(Leg), missing.Message);
        tables.Input<Leg>("legs");
        var identity = Assert.Throws<ArgumentException>(() => tables.Open("view", relation, r => r.Id));
        Assert.Contains(nameof(UnidentifiedStop), identity.Message);
        Assert.Contains("string Id", identity.Message);
        var output = Assert.Throws<ArgumentException>(() => tables.Open("view", Routes(false), r => r.Id));
        Assert.Contains("missing traversal [Stop]", output.Message);
    }

    public sealed record Choice(string Id, string? Label);

    [PostgresFact]
    public async Task RootedViewScopesSharedLookupWithoutLosingSecondaryDependencies()
    {
        var schema = "shared_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string statement) => new NpgsqlCommand(statement, sql).ExecuteNonQueryAsync();
        var roots = RelationQuery.Expression().Rooted<Leg>(l => l.Id);
        var site = roots.Optional<Location>(l => l.Location);
        var relation = roots.Project<Choice>().Identity(r => r.Id)
            .Field(r => r.Label, site, s => s.Label).BuildRelation(new("Choice"));
        Location[] available = [new("primary", "Dock"), new("extra", "Gate")];
        PostgresRootedView<Leg, Choice> View(bool scoped)
        {
            var tables = PostgresRootedView.For<Leg>(sql, "legs", r => r.Id, new(2, 3, 20), schema);
            var plan = tables.Compose("locations");
            var sites = plan.External<Location>("sites", l => l.Id, (keys, _, _) =>
            {
                Assert.Equal(["extra", "primary"], keys);
                return Task.FromResult(available);
            });
            plan.Read(async page =>
            {
                var rows = await page.Lookup(sites, l => [l.Location, l.Owner]);
                if (scoped) page.BindLookup(rows);
                else page.Bind(rows.Values);
            });
            return tables.Open("choice", relation, r => r.Id);
        }

        try
        {
            await Execute($"""
                create schema {schema};
                create table {schema}.legs(id text collate "C" primary key, owner text, location text, disabled bool);
                insert into {schema}.legs values ('a','extra','primary',false)
                """);
            var strict = View(false);
            await strict.InitializeAsync();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => strict.BackfillAsync());
            Assert.Contains(nameof(Location), error.Message);
            var view = View(true);
            await view.BackfillAsync();
            Assert.Equal("Dock", (await view.GetAsync("a"))!.Label);
            var primary = available[0];
            var extra = available[1];
            available = [extra];
            Assert.Equal(1, await view.ApplyAsync(primary, null));
            Assert.Null((await view.GetAsync("a"))!.Label);
            available = [];
            Assert.Equal(1, await view.ApplyAsync(extra, null));
            available = [extra];
            Assert.Equal(1, await view.ApplyAsync(null, extra));
            available = [new("unrequested", "Bad")];
            await Assert.ThrowsAsync<InvalidOperationException>(() => view.ApplyAsync(extra, null));
        }
        finally
        {
            await Execute($"drop schema if exists {schema} cascade");
        }
    }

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
            PostgresRootedView.ForIndexedSources<Load>(sql, "loads", r => r.Id, 2, sourceRows: 2, dependencies: 32, schema: schema)
                .Input<Leg>("legs").Derive(graph).Input<LabelOverride>("labels")
                .Input<Location>("sites", (ids, _, _) =>
                {
                    requests.Add(ids.ToArray());
                    return Task.FromResult(available);
                })
                .Open("derived", Routes(false), r => r.Id);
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
            IMaterializedView<Route> broadcast = view;
            var unrelated = new Stop("s", "a", "stop", "p");
            Assert.Equal(0, await broadcast.ApplyAsync(null, unrelated));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                broadcast.ApplyAsync(null, unrelated, new CancellationToken(true)));
            await broadcast.InitializeAsync();
            await broadcast.BackfillAsync();
            Assert.Equal(["p"], Assert.Single(requests));
            var label = new LabelOverride("a", "p", "west");
            Assert.Equal(0, await view.ApplyAsync(null, label));
            available = [new("p", "dock")];
            Assert.Equal(2, await broadcast.ApplyAsync(null, available[0]));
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
