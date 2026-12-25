using Cohesive.Relations.Compilation;
using Cohesive.Relations.Authoring;

namespace Cohesive.Relations.Tests;

public sealed class SharedLookupPageTests
{
    public sealed record Job(string Id, string? Primary);
    public sealed record Assignment(string Id, string Owner, string Unit);
    public sealed record Unit(string Id, string Kind);
    public sealed record Kind(string Id, string Name);
    public sealed record Item(string Id, string? Name);
    public sealed record Result(string Id, string? Name, IReadOnlyList<Item> Items);

    static RootedRelation<Result> Jobs(bool explicitParents = false, bool project = false, bool inline = false)
    {
        var jobs = RelationQuery.Expression().Rooted<Job>(r => r.Id);
        var primary = jobs.Optional<Unit>(r => r.Primary);
        var extra = jobs.Children<Assignment>(a => a.Owner);
        // Return to the primary binding after adding the assignment sibling.
        var type = explicitParents ? jobs.Optional<Unit, Kind>(primary, u => u.Kind)
            : primary.Optional<Kind>(u => u.Kind);
        var unit = explicitParents ? jobs.Optional<Assignment, Unit>(extra, a => a.Unit)
            : extra.Optional<Unit>(a => a.Unit);
        var kind = explicitParents ? jobs.Optional<Unit, Kind>(unit, u => u.Kind)
            : unit.Optional<Kind>(u => u.Kind);
        if (inline)
            return jobs.Project(j => new Result(j.Id, type.Row.Name,
                extra.Select(a => new Item(a.Id, kind.Row.Name)))).BuildRelation(new("Jobs"));
        if (project)
        {
            var items = extra.ProjectMany(a => a.Id, a => new Item(a.Id, kind.Row.Name));
            return jobs.Project(j => new Result(j.Id, type.Row.Name, items.Items)).BuildRelation(new("Jobs"));
        }
        return jobs.Project<Result>().Identity(r => r.Id)
            .Field(r => r.Name, type, k => k.Name)
            .Collection(r => r.Items, extra, a => a.Id, i => i.Id,
                child => child.Field(i => i.Name, kind, k => k.Name))
            .BuildRelation(new("Jobs"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ParentBindingsPreserveTheCompiledPlan(bool project, bool inline)
    {
        var expected = RelationQueryCompiledPlanReference.From(Jobs(explicitParents: true).Plan);
        var actual = RelationQueryCompiledPlanReference.From(Jobs(project: project, inline: inline).Plan);
        Assert.Equal(RelationQueryCompiledPlanReferenceFingerprinter.Compute(expected),
            RelationQueryCompiledPlanReferenceFingerprinter.Compute(actual));
    }

    [Fact]
    public async Task RootAndAssignmentPathsShareReadsAndKeepIndividualOwners()
    {
        var relation = Jobs();
        var units = new List<string[]>();
        var kinds = new List<string[]>();
        var sources = new RootedPageSources()
            .Bind<Assignment>((_, _) => Task.FromResult<Assignment[]>([
                new("1", "a", "x"), new("2", "a", "y"), new("3", "b", "missing")]))
            .Bind<Unit>((ids, _) =>
            {
                units.Add([.. ids]);
                return Task.FromResult<Unit[]>([new("x", "X"), new("y", "Y")]);
            })
            .Bind<Kind>((ids, _) =>
            {
                kinds.Add([.. ids]);
                return Task.FromResult<Kind[]>([new("X", "one"), new("Y", "two")]);
            });
        var page = await relation.ReadPageAsync<Job>([new("a", "x"), new("b", "y")], sources, new(2, 3, 9));
        Assert.Equal(["missing", "x", "y"], Assert.Single(units));
        Assert.Equal(["X", "Y"], Assert.Single(kinds));
        var a = page.Rows.Single(r => r.Id == "a");
        Assert.Equal("one", a.Name);
        Assert.Equal([new Item("1", "one"), new Item("2", "two")], a.Items);
        var b = page.Rows.Single(r => r.Id == "b");
        Assert.Equal("two", b.Name);
        Assert.Null(Assert.Single(b.Items).Name);
        Assert.Equal(9, page.Dependencies.Count);
        Assert.Contains(new("b", relation.TraversalInput<Unit>(), "missing"), page.Dependencies);
        Assert.DoesNotContain(new("b", relation.TraversalInput<Kind>(), "X"), page.Dependencies);
        Assert.Equal(["x"], relation.ChangeKeys<Unit>(new("x", "X"), null));
    }

    [Theory]
    [InlineData(1, "source row limit")]
    [InlineData(3, "outside its requested keys")]
    public async Task EnforceBoundsBeforePartitioning(int limit, string message)
    {
        var sources = new RootedPageSources()
            .Bind<Assignment>((_, _) => Task.FromResult<Assignment[]>([new("1", "a", "y")]))
            .Bind<Unit>((_, _) => Task.FromResult<Unit[]>(limit == 1
                ? [new("x", "X"), new("y", "Y")] : [new("unrequested", "X")]))
            .Bind<Kind>((_, _) => throw new InvalidOperationException("Should fail before reading kinds."));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Jobs().ReadPageAsync<Job>([new("a", "x")], sources, new(1, limit, 10)));
        Assert.Contains(message, error.Message);
    }
}
