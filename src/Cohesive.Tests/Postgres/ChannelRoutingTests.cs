using Cohesive.Execution;
using Cohesive.Integrations.Authoring;
using Cohesive.Transitions.Authoring;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

public sealed partial class AtomicPublicationTests
{
    [Fact]
    public void ChangeDeclarationsPreserveTransitionTypeAndFingerprintAllProjections()
    {
        Transition<Stock, Unit, bool> first = Reserve.EmitWhenChanged(s => s.Units, Change.Event,
            (a, b) => new StockChanged(a.Units, b.Units));
        var other = Stocks.Event<StockChanged>(new("units/second"), new("1"));
        var both = first.EmitWhenChanged(s => s.Units, other, (a, b) => new StockChanged(b.Units, a.Units));
        Assert.True(Reserve.Definition.Changes.IsDefault);
        Assert.Single(first.Definition.Changes);
        Assert.Equal(2, both.Definition.Changes.Length);
        Assert.NotEqual(first.Reference, both.Reference);
        Assert.Equal(both.Definition, both.Definition);
        Assert.Throws<ArgumentException>(() => both.Channel<StockChanged>("ambiguous"));
        Assert.Throws<ArgumentException>(() => first.Channel<MoveFact>("unknown"));
        Assert.Throws<ArgumentException>(() => first.EmitWhenChanged(s => s.Units, Change.Event,
            (a, b) => new StockChanged(a.Units, b.Units)));
        var feed = both.Channel<StockChanged>("updates", Change.Event.Id);
        var validation = ChannelDefinitionValidator.Validate(feed.Definition);
        Assert.True(validation.IsValid, string.Join("; ", validation.Diagnostics.Select(d => d.Message)));
        var subscriber = feed.Subscribe("subscriber").WhereEquals(f => f.Before, 4);
        Assert.Equal("updates", subscriber.Channel);
        Assert.True(subscriber.MatchesPreview(feed.Execute(new("s", "local", 4), default, new("a")).Change));
        Assert.Null(feed.Execute(new("s", "local", 0), default, new("b")).Change);
        Assert.Equal(new StockChanged(3, 4), both.Channel<StockChanged>("other", other.Id)
            .Execute(new("s", "local", 4), default, new("c")).Change!.Fact);
    }

    [Fact]
    public void ProviderPolicyExplainsEligibilityAndRetainsWinningAccounts()
    {
        string[] required = ["cold"];
        ProviderRouting<MoveFact> Policy(string preferred) => new(e => e.Partner, e => e.To,
            [new("buyer", required, preferred)], [new("east", [
                new("dry", [], "a"), new("sea", ["cold"], "b"), new("air", ["cold"], "c")])]);
        var policy = Policy("air");
        var earlier = policy.Exclusive("done");
        var later = Policy("dry").Exclusive("done");
        required[0] = "missing";
        var move = new MoveFact("buyer", "east");
        var decision = policy.Choose(move);
        Assert.Equal("cold", Assert.Single(decision.Candidates[0].Missing));
        Assert.Equal("air", decision.Destination!.Provider);
        Assert.True(later.TryResolve(move, out var next));
        Assert.Equal("sea", next.Provider);
        Assert.Equal(new ProviderRoute("buyer", "east", "air", "c"), later.Restore(earlier.Snapshot)(move));
        Assert.False(earlier.TryResolve(move with { To = "west" }, out _));
        Assert.Null(policy.Choose(move with { Partner = "Buyer" }).Destination);
        Assert.Null(policy.Choose(move with { To = null! }).Destination);
        Assert.False(Policy("air").Exclusive("done").TryResolve(move, out _));
        Assert.Throws<ArgumentException>(() => new ProviderRouting<MoveFact>(e => e.To, e => e.Partner,
            [new("a", []), new("a", [])], []));
    }
}
