using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Integrations.Authoring;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

public sealed partial class AtomicPublicationTests
{
    sealed record MoveFact(string Partner, string To);
    sealed record Destination(string Account, string Site);

    [Fact]
    public void ReactionRejectsNullKeysAndUsesOrdinalText()
    {
        ReactionAdmission<MoveFact, Destination, bool> Select(string account) =>
            Reaction.Exclusive(new[] { new Destination(account, "east") },
                (MoveFact move, Destination route) => move.Partner == route.Account && move.To == route.Site, true);
        var admission = Select("a");
        Assert.True(admission.TryResolve(new("a", "east"), out _));
        Assert.False(admission.TryResolve(new("A", "east"), out _));
        Assert.False(admission.TryResolve(new(null!, "east"), out _));
        Assert.Throws<ArgumentException>(() => Select(null!));
    }

    sealed record Dispatch(int Start, int End, string Address);

    static ReactionAdmission<StockChanged, Dispatch, string> Routes(params Dispatch[] rows) =>
        Reaction.Exclusive(rows, (StockChanged e, Dispatch r) => e.Before == r.Start && r.End == e.After,
            releaseOn: "done");

    [Fact]
    public void ReactionRouteLookupUsesBothFieldsAndFreezesSettings()
    {
        Dispatch[] routes = [new(4, 2, "red"), new(4, 3, "blue"), new(1, 3, "green")];
        var admission = Routes(routes);
        routes[1] = new(4, 3, "black");
        Assert.True(admission.TryResolve(new(4, 3), out var route));
        Assert.Equal("blue", route.Address);
        Assert.False(admission.TryResolve(new(1, 2), out _));
        Assert.False(Routes().TryResolve(new(4, 3), out _));
        Assert.Throws<ArgumentException>(() => Routes(new(4, 3, "a"), new(4, 3, "b")));
        Assert.Throws<ArgumentException>(() => Reaction.Exclusive(routes,
            (StockChanged e, Dispatch r) => r.Start == r.End, "done"));
        Assert.Throws<ArgumentException>(() => Reaction.Exclusive(routes,
            (StockChanged e, Dispatch r) => r.End == e.After || r.Start == e.Before, "done"));
    }

    [Fact]
    public async Task ReactionPinsRouteValuesByEditionAndJoinBySubscription()
    {
        using var client = new HttpClient(new FinishGate()) { BaseAddress = new("https://example.test/") };
        var actions = new Reactions(client);
        var target = new React(actions);
        var earlier = Change.Subscribe("one").StartDurable(target, actions.Requests,
            admission: Routes(new Dispatch(4, 3, "red")), input: (_, _, route) => route.Address);
        var policy = Routes(new Dispatch(4, 3, "blue"));
        var current = Change.Subscribe("one").StartDurable(target, actions.Requests,
            admission: policy, input: (_, _, route) => route.Address);
        var second = Change.Subscribe("two").StartDurable(target, actions.Requests,
            admission: policy, input: (_, _, route) => route.Address);
        var changed = Change.Subscribe("one").StartDurable(target, actions.Requests,
            admission: Reaction.Exclusive(new[] { new Dispatch(4, 3, "blue") },
                (StockChanged e, Dispatch r) => r.Start == e.Before, "done"),
            input: (_, _, route) => route.Address);
        Assert.NotNull(current.RouteMatch);
        Assert.Equal(earlier.RouteFingerprint, current.RouteFingerprint);
        Assert.Equal(current.RouteFingerprint, second.RouteFingerprint);
        Assert.NotEqual(current.RouteFingerprint, changed.RouteFingerprint);
        var restore = current.Bind(null!);
        var project = restore(earlier.Snapshot);
        Assert.Equal("red", (await project(new("original"), new(4, 3), default)).Input);
        Assert.Equal("blue", (await restore(current.Snapshot)(new("new"), new(4, 3), default)).Input);
        Assert.Throws<InvalidDataException>(() => { _ = project(new("bad"), new(4, 2), default); });
        Assert.Throws<ArgumentException>(() => PostgresPersistenceBindings.Define(new("shop"),
            b => b.PublishChanges(Stocks, Change, "local", current, _ => true)));
    }
}
