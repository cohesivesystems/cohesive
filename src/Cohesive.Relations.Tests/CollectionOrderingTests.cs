using System.Text.Json.Serialization;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;
using Cohesive.Relations.Serialization;

namespace Cohesive.Relations.Tests;

public sealed class CollectionOrderingTests
{
    public sealed record Parent(string Id);
    public sealed record Child(string Id, string OwnerId, long Position);
    public sealed record Item(string Id, [property: JsonPropertyName("rank")] long Position);
    public sealed record Result(string Id, IReadOnlyList<Item> Items);

    static RootedRelation<Result> Build(Action<NestedQueryChildBuilder<Result, Item>> configure)
    {
        var author = RelationQuery.Expression();
        var parents = author.Source<Parent>();
        var children = author.TraverseInverse(parents, author.Relationship<Child, Parent>(c => c.OwnerId),
            requirement: QueryInputRequirement.Optional);
        return author.SingleOrDefault<Result>().From(children, parents, p => p.Id)
            .Identity(d => d.Id)
            .Collection(d => d.Items, children, c => c.Id, i => i.Id, child =>
            {
                configure(child);
                child.Field(i => i.Position, children, c => c.Position);
            }).BuildRelation(new("Order"));
    }

    [Fact]
    public async Task WireFieldSurvivesRoundTripAndBreaksTiesByOrdinalIdentity()
    {
        var ordered = Build(c => c.OrderBy(i => i.Position));
        var plain = Build(_ => { });
        var json = RelationQueryJsonSerializer.Serialize(ordered.Definition.DefinitionDocument);
        var restored = RelationQueryJsonSerializer.Deserialize(json);
        Assert.NotEqual(plain.Definition.DefinitionDocument.DefinitionFingerprint, restored.DefinitionFingerprint);
        var definition = Assert.IsType<RelationDefinition>(restored.Definition);
        Assert.Equal("rank", Assert.Single(definition.Assembly!.Collections).OrderBy!.Value.Segments[0].Segment);
        Child[] items = [new("a", "p", long.MaxValue), new("z", "p", long.MinValue), new("b", "p", long.MinValue)];
        var result = await ordered.MapInMemoryAsync(new[] { new Parent("p") }, s => s.BindChildren(items));
        Assert.Equal(["b", "z", "a"], Assert.Single(result.Rows).Items.Select(i => i.Id));
    }

    [Fact]
    public void RejectsComputedAndRepeatedOrdering()
    {
        Assert.Throws<ArgumentException>(() => Build(c => c.OrderBy(i => i.Position + 1)));
        Assert.Throws<InvalidOperationException>(() => Build(c => c.OrderBy(i => i.Position).OrderBy(i => i.Position)));
    }
}
