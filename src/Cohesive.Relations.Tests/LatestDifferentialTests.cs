using Cohesive.Relations.IR;

namespace Cohesive.Relations.Tests;

public sealed class LatestDifferentialTests
{
    sealed record Item(string Pool, bool Held);
    sealed record Offer(int Owner, string Id, long From, long Until, bool Approved, bool Visible, Item[] Items);
    sealed record Total(string Pool, int Owners);
    static DifferentialPlan Plan(QuerySortDirection order = QuerySortDirection.Ascending)
    {
        var q = new DifferentialQuery<Offer, Item>();
        var pool = new QueryOrdering(q.Item(i => i.Pool));
        var owners = new DifferentialCount("owners", CountDomain.Owners);
        return q.DefineLatest(o => o.Owner, o => o.Id, o => o.Items,
        [
            new([pool], [new("all", [owners], [])]),
            new([pool], [new("approved", [owners], [])], q.Row(o => o.Visible), Expr.Not(q.Item(i => i.Held)))
                { Eligible = q.Row(o => o.Approved) }
        ], clock => o => o.From <= clock.Value && clock.Value < o.Until, order);
    }

    [Fact]
    public void PersistedWinnersFilterBeforeRankingAndExpandAfterRanking()
    {
        var json = Plan().Serialize();
        var plan = DifferentialPlan.Deserialize(json);
        Assert.Equal(json, plan.Serialize());
        var run = new LatestDifferentialExecution<int, string, Offer, Item>(plan);
        var all = run.Report<Total>("all");
        var approved = run.Report<Total>("approved");
        Offer original = new(1, "x", -1, 9, true, true, [new("old", false), new("old", false)]);
        run.Replace(original);
        run.Replace(original with { Owner = 2 });
        Assert.Equal(new Total("old", 2), Assert.Single(approved.Snapshot()));
        var newer = original with { Id = "y", From = 1, Until = 5, Approved = false, Items = [new("new", false)] };
        run.Replace(newer);
        newer.Items[0] = new("mutated", false);
        run.AdvanceTo(1);
        Assert.Equal([new Total("new", 1), new Total("old", 1)], all.Snapshot());
        Assert.Equal(new Total("old", 2), Assert.Single(approved.Snapshot()));
        run.Replace(newer with { Approved = true, Visible = false });
        Assert.Equal(new Total("old", 1), Assert.Single(approved.Snapshot()));
        run.Replace(newer with { Approved = true, Items = [new("held", true)] });
        Assert.Equal(new Total("old", 1), Assert.Single(approved.Snapshot()));
        run.Remove(1, "y");
        Assert.Equal(new Total("old", 2), Assert.Single(approved.Snapshot()));
        run.Replace(newer);
        run.AdvanceTo(5);
        Assert.Equal(new Total("old", 2), Assert.Single(all.Snapshot()));
        run.AdvanceTo(9);
        Assert.Empty(all.Snapshot());
    }

    [Theory]
    [InlineData(QuerySortDirection.Ascending, "Z")]
    [InlineData(QuerySortDirection.Descending, "a")]
    public void TieOrderSurvivesRoundTrip(QuerySortDirection order, string expected)
    {
        var run = new LatestDifferentialExecution<int, string, Offer, Item>(
            DifferentialPlan.Deserialize(Plan(order).Serialize()));
        var totals = run.Report<Total>("all");
        foreach (var id in new[] { "a", "Z" })
            run.Replace(new(1, id, 0, 2, true, true, [new(id, false)]));
        Assert.Equal(expected, Assert.Single(totals.Snapshot()).Pool);
    }

    [Fact]
    public void RefuseInvalidOrLossyLowering()
    {
        var plan = Plan();
        void Reject(DifferentialPlan bad) => Assert.Throws<ArgumentException>(
            () => new LatestDifferentialExecution<int, string, Offer, Item>(bad));
        Reject(plan with { LatestBy = new(plan.Owner) });
        Reject(plan with { Clock = null });
        Reject(plan with { Groups = [plan.Groups[0], plan.Groups[0]] });
        var group = plan.Groups[0];
        Reject(plan with { Groups = [group with { Eligible = group.Keys[0].Key }] });
        Assert.Throws<ArgumentException>(() => new DifferentialExecution<int, Offer, Item>(plan));
        Assert.Throws<System.Text.Json.JsonException>(() =>
            DifferentialPlan.Deserialize((plan with { Version = 1 }).Serialize()));
    }
}
