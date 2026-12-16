using Cohesive.Relations.Authoring;

namespace Cohesive.Relations.Tests;

public sealed class InverseChainPageTests
{
    public sealed record Job(string Id);
    public sealed record Part(string Id, string JobId);
    public sealed record Note(string Id, string PartId);
    public sealed record Item(string Id);
    public sealed record Summary(string Id, IReadOnlyList<Item> Parts, IReadOnlyList<Item> Notes);

    [Fact]
    public async Task ChildrenOfChildrenKeepOriginalOwnersAndEmptyMemberships()
    {
        var jobs = RelationQuery.Expression().Rooted<Job>(j => j.Id);
        var parts = jobs.Children<Part>(p => p.JobId);
        var notes = jobs.Children<Part, Note>(parts, n => n.PartId);
        var relation = jobs.Project<Summary>().Identity(s => s.Id)
            .Collection(s => s.Parts, parts, p => p.Id, i => i.Id, _ => { })
            .Collection(s => s.Notes, notes, n => n.Id, i => i.Id, _ => { })
            .BuildRelation(new("Notes"));
        var sources = new RootedPageSources()
            .Bind<Part>((_, _) => Task.FromResult<Part[]>([new("z", "a"), new("x", "a"), new("y", "b")]))
            .Bind<Note>((keys, _) =>
            {
                Assert.Equal(["x", "y", "z"], keys);
                return Task.FromResult<Note[]>([new("2", "z"), new("1", "x")]);
            });
        var result = await relation.ReadPageAsync<Job>([new("a"), new("b")], sources, new(2, 3, 5));
        Assert.Equal(["1", "2"], result.Rows.Single(x => x.Id == "a").Notes.Select(n => n.Id));
        Assert.Empty(result.Rows.Single(x => x.Id == "b").Notes);
        Assert.Contains(new("b", relation.TraversalInput<Note>(), "y"), result.Dependencies);
        Assert.Equal(["x", "y"], relation.ChangeKeys<Note>(new("1", "x"), new("1", "y")));
    }
}
