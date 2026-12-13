using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    public sealed record Load(string Id);
    public sealed record Stop(string Id, string LoadId, string Name, string Code);
    public sealed record Item(string Id, string Label);
    public sealed record Route(string Id, IReadOnlyList<Item> Stops);

    static RootedRelation<Route> Routes(bool useCode)
    {
        var author = RelationQuery.Expression();
        var loads = author.Source<Load>();
        var stops = author.TraverseInverse(loads.Node, loads.Binding,
            author.Relationship<Stop, Load>(s => s.LoadId, id: new("Stop.Load")),
            joinKind: JoinKind.Left, requirement: QueryInputRequirement.Optional);
        return author.SingleOrDefault<Route>().From(stops, loads, l => l.Id)
            .Identity(r => r.Id)
            .Collection(r => r.Stops, stops, s => s.Id, i => i.Id, child =>
            {
                if (useCode)
                    child.Field(i => i.Label, stops, s => s.Code);
                else
                    child.Field(i => i.Label, stops, s => s.Name);
            }).BuildRelation(new("Route"));
    }

    [PostgresFact]
    public async Task RootedViewPublishesOnlyCompleteRevisionsAndResumesAfterRollback()
    {
        var schema = "rooted_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        var stop = new Stop("1", "a", "Dock", "D");
        var sources = new RootedPageSources().Bind<Stop>((keys, _) =>
            Task.FromResult<Stop[]>(keys.Contains(stop.LoadId) ? [stop] : []));
        PostgresRootedView<Load, Route> Bind(RootedRelation<Route> relation) =>
            new(sql, "routes", relation, sources, "loads", "id", row => new Load(row.GetString(0)),
                route => route.Id, new(1, 3, 5), schema);
        async Task Execute(string text)
        {
            await using var command = new NpgsqlCommand(text, sql);
            await command.ExecuteNonQueryAsync();
        }
        async Task<object?> Scalar(string text)
        {
            await using var command = new NpgsqlCommand(text, sql);
            return await command.ExecuteScalarAsync();
        }

        await Execute($"create schema {schema}");
        try
        {
            await Execute($"""
                create table {schema}.loads(id text collate "C" primary key);
                insert into {schema}.loads values ('a'),('b');
                """);
            var old = Bind(Routes(false));
            await old.InitializeAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.GetAsync("a"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.ApplyAsync(null, stop));
            Assert.Equal(2, await old.BackfillAsync());
            Assert.Null(await old.GetAsync("absent"));
            var next = Routes(true);
            var current = Bind(next);
            await current.InitializeAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => current.GetAsync("a"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => current.ApplyAsync(null, stop));

            // Reject the second page after its document insert. Only the first checkpoint may survive.
            await Execute($"""
                alter table {schema}.cohesive_root_dependencies
                add constraint fail_page check (root <> 'b') not valid
                """);
            var failure = await Assert.ThrowsAsync<PostgresException>(() => current.BackfillAsync());
            Assert.Equal("fail_page", failure.ConstraintName);
            Assert.Equal("a", await Scalar($"select last_root from {schema}.cohesive_root_generations where last_root is not null"));
            Assert.Equal(3L, await Scalar($"select count(*) from {schema}.cohesive_root_documents"));
            Assert.Equal("Dock", Assert.Single((await old.GetAsync("a"))!.Stops).Label);
            await Assert.ThrowsAsync<InvalidOperationException>(() => current.GetAsync("a"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.ApplyAsync(stop, null));
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.BackfillAsync());
            await sql.CloseAsync();
            await sql.OpenAsync();
            await Execute($"alter table {schema}.cohesive_root_dependencies drop constraint fail_page");
            current = Bind(Routes(true));
            Assert.Equal(1, await current.BackfillAsync());
            Assert.Equal("D", Assert.Single((await current.GetAsync("a"))!.Stops).Label);
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.GetAsync("a"));
            Assert.Equal(1L, await Scalar($"select count(*) from {schema}.cohesive_root_generations"));
            Assert.Equal(2L, await Scalar($"select count(*) from {schema}.cohesive_root_dependencies"));
            Assert.Equal(next.Plan.InputContract.Traversals.Single().Input.Id.Value,
                await Scalar($"select distinct input_id from {schema}.cohesive_root_dependencies"));

            var before = stop;
            stop = stop with { LoadId = "b" };
            Assert.Equal(2, await current.ApplyAsync(before, stop));
            Assert.Empty((await current.GetAsync("a"))!.Stops);
            Assert.Equal("D", Assert.Single((await current.GetAsync("b"))!.Stops).Label);
            await Execute($"delete from {schema}.loads where id='b'");
            Assert.Equal(1, await current.ApplyAsync(new Load("b"), null));
            Assert.Null(await current.GetAsync("b"));
            Assert.Equal(0, await current.ApplyAsync(stop, null));
            await Execute($"delete from {schema}.loads");
            Assert.Equal(0, await current.BackfillAsync());
            Assert.Null(await current.GetAsync("a"));
            Assert.Equal(0L, await Scalar($"select count(*) from {schema}.cohesive_root_documents"));
            await Execute($"update {schema}.cohesive_root_schema set version=999");
            await Assert.ThrowsAsync<InvalidOperationException>(() => current.InitializeAsync());
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }
}
