using Cohesive.Adapters.Postgres;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    public sealed record Leg(string Id, string Owner, string Location, bool Disabled);
    public sealed record LabelOverride(string Owner, string Location, string Label);
    public sealed record Location(string Id, string Label);

    [PostgresFact]
    public async Task RootedViewComposesConditionalPairsAcrossRestartAndReplay()
    {
        var schema = "page_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string statement) => new NpgsqlCommand(statement, sql).ExecuteNonQueryAsync();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var location = new Location("p", "Dock");
        var requests = new List<string[]>();
        bool unrelated = false;
        PostgresRootedView<Load, Route> View(bool pause = false, string version = "1")
        {
            var tables = PostgresRootedView.For<Load>(sql, "loads", l => l.Id, new(1, 2, 12), schema);
            var plan = tables.Compose(version);
            var legs = plan.Table<Leg>("legs", l => l.Owner, exclude: l => l.Disabled);
            var labels = plan.Pairs<LabelOverride>("labels", a => a.Owner, a => a.Location);
            var locations = plan.External<Location>("places", p => p.Id, (keys, take, _) =>
            {
                Assert.Equal(3, take);
                requests.Add(keys.ToArray());
                return Task.FromResult<Location[]>(unrelated ? [new("other", "bad")] : [location]);
            });
            plan.Read(async page =>
            {
                if (pause && page.Roots.Any(root => root.Id == "b"))
                {
                    paused.TrySetResult();
                    await resume.Task.WaitAsync(token);
                }
                var children = await page.Children(legs, root => [root.Id]);
                var sites = await page.Lookup(locations, r => children[r.Id].Select(c => c.Location));
                var pairs = await page.Lookup(labels, r => children[r.Id].Select(c => (r.Id, c.Location)));
                page.Bind(page.Roots.SelectMany(r => children[r.Id].Select(c =>
                    new Stop(c.Id, r.Id, pairs.GetValueOrDefault((r.Id, c.Location))?.Label ?? sites[c.Location].Label, "code"))));
            });
            return tables.GroupDependenciesByRoot().Open("routes", Routes(false), r => r.Id);
        }

        try
        {
            await Execute($"""
                create schema {schema};
                create table {schema}.loads(id text collate "C" primary key);
                create table {schema}.legs(id text primary key, owner text, location text, disabled bool);
                create table {schema}.labels(owner text, location text, label text, primary key(owner,location));
                insert into {schema}.loads values ('a'),('b');
                insert into {schema}.legs values ('1','a','p',false),('2','a','p',false),
                    ('3','a','p',true),('4','b','p',false);
                """);
            var view = View();
            Assert.NotEqual(view.DependencyFingerprint, View(version: "2").DependencyFingerprint);
            await view.InitializeAsync(token);
            var hidden = new Leg("3", "a", "p", true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => view.ApplyAsync(null, hidden, token));
            await view.BackfillAsync(token);
            Assert.Equal(2, requests.Count);
            Assert.All(requests, ids => Assert.Equal(["p"], ids));
            Assert.Equal(0, await View().ApplyAsync(null, hidden, token));
            var alias = new LabelOverride("a", "p", "West");
            await Execute($"insert into {schema}.labels values ('a','p','West')");
            Assert.Equal(1, await View().ApplyAsync(null, alias, token));
            Assert.All((await view.GetAsync("a", token))!.Stops, s => Assert.Equal("West", s.Label));
            await Execute($"update {schema}.labels set owner='b'");
            var moved = alias with { Owner = "b" };
            Assert.Equal(2, await view.ApplyBatchAsync<LabelOverride>([(alias,moved),(alias,moved)], token));
            Assert.All((await view.GetAsync("a", token))!.Stops, s => Assert.Equal("Dock", s.Label));
            Assert.Equal("West", Assert.Single((await view.GetAsync("b", token))!.Stops).Label);
            unrelated = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => view.ApplyAsync(null, location, token));
            unrelated = false;
            await Execute($"update {schema}.legs set disabled=false where id='3'");
            var active = hidden with { Disabled = false };
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => view.ApplyAsync(hidden, active, token));
            Assert.Contains("source row limit", error.Message);
            Assert.Equal(2, (await view.GetAsync("a", token))!.Stops.Count);
            await Execute($"update {schema}.legs set disabled=true where id='3'");

            // The scan has already persisted a. Replay must invalidate its composed input.
            var scan = View(pause: true).BackfillAsync(token);
            await paused.Task.WaitAsync(token);
            try
            {
                var prior = location;
                location = location with { Label = "Latest" };
                Assert.Equal(2, await view.ApplyAsync(prior, location, token));
            }
            finally
            {
                resume.TrySetResult();
                await scan;
            }
            Assert.All((await View().GetAsync("a", token))!.Stops, s => Assert.Equal("Latest", s.Label));

            // An interrupted, incompatible build cannot translate custom selectors.
            unrelated = true;
            var incompatible = View(version: "2");
            await Assert.ThrowsAsync<InvalidOperationException>(() => incompatible.BackfillAsync(token));
            unrelated = false;
            var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() => view.ApplyAsync(null, location, token));
            Assert.Contains("cross-revision", blocked.Message);
            var pending = await incompatible.PendingBackfillAsync(token);
            Assert.True(await incompatible.AbortBackfillAsync(pending!.Value, token));
            Assert.Equal(2, await view.ApplyAsync(null, location, token));
        }
        finally
        {
            await Execute($"drop schema if exists {schema} cascade");
        }
    }
}
