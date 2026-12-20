using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Cohesive.Transitions.Authoring;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class ConciseQueryTests
{
    public sealed record Header(string Id, string Tenant, int Number);
    public sealed record Line(string Id, string OrderId, int Units);
    public sealed record Note(string Id, string OrderId);
    public sealed record Item(string Id, int Units);
    public sealed record Comment(string Id);
    public sealed record Basket(string Id, IReadOnlyList<Item> Lines);
    public sealed record Detail(string Id, IReadOnlyList<Item> Lines, IReadOnlyList<Comment> Notes);

    [Fact]
    public void Page_retains_the_direct_array_and_parameter_contract()
    {
        var page = RelationQuery.Where((Header o, int cursor) => o.Tenant == "local" && o.Number > cursor)
            .Array("page", rows => rows.Select(o => new Header(o.Id, o.Tenant, o.Number))
                .OrderBy(o => o.Number).Take(8), "Page");

        var q = RelationQuery.Expression();
        var cursor = q.Parameter<int>("cursor");
        var original = q.Source<Header>().Where(o => o.Tenant == "local" && o.Number > cursor.Value)
            .Select(o => new Header(o.Id, o.Tenant, o.Number))
            .OrderBy(o => o.Number).Take(8).BuildArrayQuery(new("page"), new("Page"), cursor);
        Assert.True(page.IsDirectRowArray);
        Assert.Equal(original.CompilationRequest.DefinitionDocument.DefinitionFingerprint,
            page.CompilationRequest.DefinitionDocument.DefinitionFingerprint);
        using var db = NpgsqlDataSource.Create("Host=localhost;Database=unused;Username=test");
        var store = PostgresPersistenceBindings.Define(new("bench"), b => b.ReadTables(t =>
        {
            t.UseOrdinalTextEquality();
            t.Table<Header>("orders").OrderedIdentity(o => o.Number);
        })).Bind(db, "bench");
        Assert.True(store.Query(page, maximumBytes: 65536).HasCompiledProjection);
        var direct = RelationQuery.Where((Header o, int cursor) => o.Tenant == "local" && o.Number > cursor)
            .Array("direct", rows => rows.OrderBy(o => o.Number).Take(8));
        Assert.True(store.Query(direct, maximumBytes: 65536).HasCompiledProjection);
        var unbounded = RelationQuery.Where((Header o, int after) => o.Number > after)
            .Array("all", rows => rows);
        Assert.Throws<ArgumentException>(() => store.Query(unbounded, maximumBytes: 65536));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Query(page, maximumBytes: 0));
    }

    [Fact]
    public void Reusable_child_projections_preserve_both_explicit_query_definitions()
    {
        var model = new DomainModelBuilder();
        var orders = model.Entity<Header>("bench/order");
        var lines = model.Entity<Line>("bench/line");
        var notes = model.Entity<Note>("bench/note");
        var owner = lines.References(l => l.OrderId, orders);
        var author = notes.References(n => n.OrderId, orders);
        var items = owner.Project(l => new Item(l.Id, l.Units));
        var comments = author.Project(n => new Comment(n.Id));
        var byId = orders.Where((Header o, string id) => o.Id == id && o.Tenant == "local");
        var basket = byId.SingleOrDefault("basket", o => new Basket(o.Id, items.For(o)));
        var detail = byId.SingleOrDefault("details", o => new Detail(o.Id, items.For(o), comments.For(o)));

        var input = new QueryModelBuilder().WithInput<string>("id");
        var simple = input.SingleOrDefault<Basket>("basket", (q, id, result) =>
        {
            var root = q.Source(orders).Where(o => o.Id == id.Value && o.Tenant == "local");
            var children = root.TraverseInverse(owner);
            return result.From(children).Key(root, o => o.Id, x => x.Id)
                .Collection(x => x.Lines, children, l => l.Id, x => x.Id,
                    c => c.Field(x => x.Units, children, l => l.Units));
        });
        var siblings = input.SingleOrDefault<Detail>("details", (q, id, result) =>
        {
            var root = q.Source(orders).Where(o => o.Id == id.Value && o.Tenant == "local");
            var children = root.TraverseInverse(owner);
            var other = q.TraverseInverse(children.Node, root.Binding, author);
            return result.From(other).Key(root, o => o.Id, x => x.Id)
                .Collection(x => x.Lines, children, l => l.Id, x => x.Id,
                    c => c.Field(x => x.Units, children, l => l.Units))
                .Collection(x => x.Notes, other, n => n.Id, x => x.Id, _ => { });
        });
        Assert.Equal(simple.CompilationRequest.DefinitionDocument.DefinitionFingerprint,
            basket.CompilationRequest.DefinitionDocument.DefinitionFingerprint);
        Assert.Equal(siblings.CompilationRequest.DefinitionDocument.DefinitionFingerprint,
            detail.CompilationRequest.DefinitionDocument.DefinitionFingerprint);

        // Feed the four joined rows in reverse order. Each child occurs twice.
        static ObservationValue Row(string? line, int? units, string? note) =>
            ObservationValue.FromObject(new { slot_0 = "a", slot_1 = line, slot_2 = units, slot_3 = note });
        var value = Assert.IsType<Detail>(detail.AssembleResult([
            Row("2", 7, "y"), Row("2", 7, "x"), Row("1", 5, "y"), Row("1", 5, "x")]));
        Assert.Equal([new Item("1", 5), new Item("2", 7)], value.Lines);
        Assert.Equal([new Comment("x"), new Comment("y")], value.Notes);
        var empty = Assert.IsType<Detail>(detail.AssembleResult([Row(null, null, null)]));
        Assert.Empty(empty.Lines);
        Assert.Empty(empty.Notes);
        Assert.Null(detail.AssembleResult([]));
    }

    public sealed record Summary(string Key, int Sequence);

    [Fact]
    public void Parent_fields_can_be_renamed()
    {
        var query = RelationQuery.Where((Header o, int number) => o.Number == number)
            .SingleOrDefault("summary", o => new Summary(o.Id, o.Number));
        var row = ObservationValue.FromObject(new { slot_0 = "a", slot_1 = 42 });
        Assert.Equal(new Summary("a", 42), query.AssembleResult([row]));
    }

    [Fact]
    public void Child_projection_getters_never_execute_during_authoring()
    {
        var byId = RelationQuery.Where((Header o, string id) => o.Id == id);
        Assert.Throws<ArgumentException>(() =>
            byId.SingleOrDefault("unsafe", o => new Basket(o.Id, UnsafeItems.For(o))));
    }

    public sealed record NoKey(string Label);
    public sealed record Duplicate(string First, string Second);
    public sealed record BadBasket(string Id, IReadOnlyList<Comment> Comments);

    [Fact]
    public void Inferred_identity_must_be_unambiguous_and_projected_once_on_each_side()
    {
        var missing = RelationQuery.Where((NoKey row, string label) => row.Label == label);
        Assert.Throws<ArgumentException>(() => missing.SingleOrDefault("missing", row => new Comment(row.Label)));
        var model = new DomainModelBuilder();
        var orders = model.Entity<Header>("bench/order");
        var lines = model.Entity<Line>("bench/line");
        var byId = orders.Where((Header o, string id) => o.Id == id);
        Assert.Throws<ArgumentException>(() => byId.SingleOrDefault("twice", o => new Duplicate(o.Id, o.Id)));
        var bad = lines.References(l => l.OrderId, orders).Project(l => new Comment(l.OrderId));
        Assert.Throws<ArgumentException>(() => byId.SingleOrDefault("bad", o => new BadBasket(o.Id, bad.For(o))));
    }

    static QueryChildren<Header, Line, Item> UnsafeItems =>
        throw new InvalidOperationException("Authoring must not invoke a getter.");

    [Fact]
    public void Rejects_missing_identity_wrong_parent_and_unreferenced_input()
    {
        var model = new DomainModelBuilder();
        var orders = model.Entity<Header>("bench/order");
        var lines = model.Entity<Line>("bench/line");
        var items = lines.References(l => l.OrderId, orders).Project(l => new Item(l.Id, l.Units));
        var byId = orders.Where((Header o, string id) => o.Id == id);
        Assert.Throws<ArgumentException>(() => byId.SingleOrDefault("wrong", o => new Basket(o.Tenant, items.For(o))));
        Assert.Throws<ArgumentException>(() => byId.SingleOrDefault("foreign", o => new Basket(o.Id,
            items.For(new Header(o.Id, o.Tenant, o.Number)))));
        Assert.Throws<InvalidOperationException>(() => items.For(new Header("a", "local", 1)));
        Assert.Throws<ArgumentException>(() => orders.Where((Header o, int unused) => o.Number > 0)
            .Array("unused", rows => rows));
    }
}
