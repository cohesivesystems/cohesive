using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    public sealed record Sale(string Id, string ParentId, string Code, long? At, bool Hidden);
    public sealed record TimedRate(string Id, string Code, long Start, string Value, long? ExpiresAt = null);
    public sealed record SaleItem(string Id, string? Value);
    public sealed record Sales(string Id, IReadOnlyList<SaleItem> Items);

    [PostgresFact]
    public async Task AsOfPagesOwnersOverBothIntervalsAndLimitsOnlyWinners()
    {
        var schema = "history_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        var branch = RelationQuery.Expression().Rooted<ParentRow>(p => p.Id);
        var sales = branch.Children<Sale>(s => s.ParentId).Where(s => !s.Hidden);
        var rate = sales.Optional<TimedRate>().On(s => s.Code, r => r.Code).AsOf(s => s.At, r => r.Start, r => r.ExpiresAt);
        var plan = branch.Project(p => new Sales(p.Id, sales.Select(s => new SaleItem(s.Id, rate.Row.Value))))
            .BuildRelation(new("TimedSales"));
        var view = PostgresRootedView.For<ParentRow>(sql, "parents", p => p.Id, new(1, 2, 20), schema)
            .Input<Sale>("sales").Input<TimedRate>("rates").Open("sales", plan, d => d.Id);
        await Execute($"create schema {schema}");
        try
        {
            await Execute($"""
                create table {schema}.parents(id text primary key, label text);
                create table {schema}.sales(id text primary key,parent_id text,code text,at bigint,hidden bool);
                create table {schema}.rates(id text primary key,code text,start bigint,value text,expires_at bigint,unique(code,start));
                insert into {schema}.parents values ('a'),('b'),('c');
                insert into {schema}.sales values ('1','a','p',5,false),('2','b','p',10,false),
                    ('3','c','q',7,false),('4','b','q',7,true);
                insert into {schema}.rates select i::text,'p',i,i::text from generate_series(1,10) i;
                """);
            Assert.Equal(0, await view.ApplyAsync<string>(null, "unrelated"));
            Assert.Equal(0, await view.ApplyBatchAsync<string>([(null, "unrelated")]));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                view.ApplyAsync<string>(null, "unrelated", new CancellationToken(true)));
            await view.InitializeAsync();
            Assert.Equal(3, await view.BackfillAsync());
            async Task<string?> Value(string id) => Assert.Single((await view.GetAsync(id))!.Items).Value;
            Assert.Equal("5", await Value("a"));
            Assert.Null(await Value("c"));
            var old = new TimedRate("5","p",5,"5");
            var moved = old with { Code = "q" };
            await Execute($"update {schema}.rates set code='q' where id='5'");
            Assert.Equal(2, await view.ApplyAsync(old, moved));
            Assert.Equal("4", await Value("a"));
            Assert.Equal("5", await Value("c"));
            var expired = moved with { ExpiresAt = 7 };
            await Execute($"update {schema}.rates set expires_at=7 where id='5'");
            Assert.Equal(1, await view.ApplyAsync(moved, expired));
            Assert.Null(await Value("c"));
            Assert.Equal(0, await view.ApplyAsync(expired, expired));
            await Execute($"update {schema}.rates set expires_at=null where id='5'");
            Assert.Equal(1, await view.ApplyBatchAsync<TimedRate>([(expired, moved)]));
            Assert.Equal("5", await Value("c"));
            await Execute($"delete from {schema}.rates where id='5'");
            Assert.Equal(1, await view.ApplyAsync(moved, null));
            Assert.Null(await Value("c"));
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }
}
