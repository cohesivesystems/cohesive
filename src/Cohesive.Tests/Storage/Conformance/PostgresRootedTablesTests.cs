using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests
{
    public sealed record ParentRow(string Id, string? Label);
    public sealed record ChildRow(string Id, string ParentId, int Rank);
    public sealed record ChildDto(string Id, int Rank);
    public sealed record ParentDto(string Id, string? Label, IReadOnlyList<ChildDto> Children);

    static RootedRelation<ParentDto> ParentPlan()
    {
        var branch = RelationQuery.Expression().Rooted<ParentRow>(p => p.Id);
        var children = branch.Children<ChildRow>(c => c.ParentId);
        return branch.Project<ParentDto>().Identity(d => d.Id)
            .Field(d => d.Label, branch.Root, p => p.Label)
            .Collection(d => d.Children, children, c => c.Id, d => d.Id,
                child => child.Field(d => d.Rank, children, c => c.Rank))
            .BuildRelation(new("Parents"));
    }

    [Fact]
    public void RootedViewValidatesOrderingAndTableBindingsBeforeReading()
    {
        var plan = ParentPlan();
        Assert.Throws<ArgumentException>(() => plan.OrderPageChildrenBy(nameof(ChildDto.Id)));
        Assert.Throws<ArgumentException>(() => plan.OrderPageChildrenBy("absent"));
        using var sql = new NpgsqlConnection();
        Assert.Throws<ArgumentException>(() => PostgresRootedView.For<ParentRow>(sql, "parents",
            x => x.Id.Trim(), new(1, 1, 5)));
        Assert.Throws<ArgumentException>(() => PostgresRootedView.For<ParentRow>(sql, "parents",
            x => x.Id, new(1, 1, 5, ConcurrentReads: 2)));
    }

    [PostgresFact]
    public async Task RootedViewTypedTablesOrderWithinBudgetAndRefreshAfterOverflow()
    {
        var schema = "paged_" + Guid.NewGuid().ToString("N");
        await using var sql = new NpgsqlConnection(Environment.GetEnvironmentVariable(ConnectionVariable));
        await sql.OpenAsync();
        Task Execute(string text) => new NpgsqlCommand(text, sql).ExecuteNonQueryAsync();
        await Execute($"create schema {schema}");
        try
        {
            await Execute($"""
                create table {schema}.parents(label text, id text collate "C" primary key);
                create table {schema}.children(id text primary key, parent_id text, rank int);
                insert into {schema}.parents values(null,'a'),('empty','b');
                insert into {schema}.children values('a','a',9),('z','a',-1),('x','a',-1);
                """);
            var plan = ParentPlan();
            var ordered = plan.OrderPageChildrenBy(nameof(ChildDto.Rank));
            Assert.Null(plan.PageChildOrderField);
            PostgresRootedView<ParentRow, ParentDto> Bind(RootedRelation<ParentDto> relation, int limit) =>
                PostgresRootedView.For<ParentRow>(sql, "parents", p => p.Id, new(1, limit, 10), schema)
                    .Table<ChildRow>("children", c => c.ParentId).Open("parents", relation, d => d.Id);
            var tooSmall = Bind(ordered, 2);
            await tooSmall.InitializeAsync();
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => tooSmall.BackfillAsync());
            Assert.Contains("source row limit", failure.Message);
            var view = Bind(ordered, 3);
            Assert.NotEqual(Bind(plan, 3).Revision, view.Revision);
            await view.BackfillAsync();
            var a = await view.GetAsync("a");
            Assert.Null(a!.Label);
            Assert.Equal(["x", "z", "a"], a.Children.Select(c => c.Id));
            Assert.Empty((await view.GetAsync("b"))!.Children);
            await Execute($"update {schema}.children set rank=-2 where id='a'");
            await view.ApplyAsync(new ChildRow("a", "a", 9), new ChildRow("a", "a", -2));
            Assert.Equal(["a", "x", "z"], (await view.GetAsync("a"))!.Children.Select(c => c.Id));
        }
        finally
        {
            await Execute($"drop schema {schema} cascade");
        }
    }
}
