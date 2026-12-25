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
    public void AllocationSharesFilteredChildrenAndCorrectedWinnerLifetime()
    {
        var run = new LatestDifferentialExecution<int, string, Offer, Item>(DifferentialPlan.Deserialize(Plan().Serialize()));
        var branch = run.SelectedItems("approved");
        var allocation = branch.AllocateByKey(i => i.Pool, o => o.From);
        var edits = run.Corrections<int, Offer>(Comparer<int>.Default, (_, edit) => edit);
        allocation.SetDemand(2, int.MaxValue, 1);
        Offer first = new(1, "base", -5, 20, true, true, [new("x", false), new("y", true)]);
        run.Replace(first);
        run.Replace(first with { Owner = 2, From = 0, Until = 10 });
        Assert.Equal(("x", 2), Assert.Single(allocation.Awards()));
        edits.Replace(2, "base", 1, first with { Owner = 2, From = 0, Until = 10, Visible = false }, 0, 5);
        Assert.Equal(("x", 1), Assert.Single(allocation.Awards()));
        run.AdvanceTo(5);
        Assert.Equal(("x", 2), Assert.Single(allocation.Awards()));
        allocation.SetPolicy(2, AllocationPolicy<string>.Default.RequireAtLeast(2));
        Assert.Equal(("x", 1), Assert.Single(allocation.Awards()));
        Assert.Equal((2, 1), Assert.Single(allocation.Shortages()));
        allocation.SetPolicy(2, AllocationPolicy<string>.Default);
        Assert.Equal(("x", 2), Assert.Single(allocation.Awards()));
        allocation.SetAtomicProposals(2, [["x", "y"]]);
        Assert.Equal(("x", 1), Assert.Single(allocation.Awards()));
        allocation.SetAtomicProposals(2, []);
        allocation.SetEligible(2, "x", false);
        Assert.Equal(("x", 1), Assert.Single(allocation.Awards()));
        allocation.SetEligible(2, "x", true);
        allocation.SetResources("x", ["shared"]);
        allocation.SetResourceCapacity("shared", 0);
        Assert.Empty(allocation.Awards());
        allocation.SetResourceCapacity("shared", 1);
        Assert.Equal(("x", 2), Assert.Single(allocation.Awards()));
        run.AdvanceTo(10);
        Assert.Equal(("x", 1), Assert.Single(allocation.Awards()));
        Assert.Throws<InvalidOperationException>(() => branch.AllocateByKey(i => i.Pool, o => o.From));
    }

    [Fact]
    public void ObserveCorrectedParentsWithOriginalStartAndNoFallbackAfterParentFilter()
    {
        var run = new LatestDifferentialExecution<int, string, Offer, Item>(
            DifferentialPlan.Deserialize(Plan().Serialize()));
        var changes = new List<(int Owner, Offer? Row, long Start)>();
        void Check(Offer expected)
        {
            var (owner, row, start) = changes[^1];
            Assert.NotNull(row);
            Assert.Equal(expected.Owner, owner);
            Assert.Equal(expected.From, start);
            Assert.Equal(expected.Items, row.Items);
            Assert.Equal(expected, row with { Items = expected.Items });
        }
        var edits = run.Corrections<int, Offer>(Comparer<int>.Default, (_, edit) => edit);
        run.ObserveSelected("approved", (key, row, start) => changes.Add((key, row, start)));
        Assert.Throws<KeyNotFoundException>(() => run.ObserveSelected("missing", (_, _, _) => { }));
        Assert.Throws<ArgumentNullException>(() => run.ObserveSelected("approved", null!));
        Offer first = new(1, "a", -7, 20, true, true, []);
        var next = first with { Id = "b", From = 2, Until = 10, Items = [new("held", true)] };
        run.Replace(first);
        run.Replace(next);
        Assert.Throws<InvalidOperationException>(() => run.ObserveSelected("all", (_, _, _) => { }));
        Assert.Single(changes);
        Check(first);
        run.AdvanceTo(3);
        Check(next);
        var revised = next with { Items = [new("corrected", false)] };
        edits.Replace(1, "b", 1, revised, 3, 9);
        Check(revised);
        edits.Replace(1, "b", 0, next with { Visible = false }, 3, 5);
        Assert.Equal((1, (Offer?)null, 0L), changes[^1]);
        run.AdvanceTo(5);
        Check(revised);
        edits.Replace(1, "b", 3, next with { Approved = false }, 5, 8);
        Check(first);
        run.AdvanceTo(8);
        Check(revised);
        run.AdvanceTo(10);
        Check(first);
        run.Remove(1, "a");
        Assert.Equal((1, (Offer?)null, 0L), changes[^1]);
    }

    [Fact]
    public void FailedSelectedConsumerRequiresRebuild()
    {
        var run = new LatestDifferentialExecution<int, string, Offer, Item>(Plan());
        run.ObserveSelected("approved", (_, _, _) => throw new ApplicationException());
        Assert.Throws<ApplicationException>(() => run.Replace(new(1, "a", 0, 1, true, true, [])));
        Assert.Throws<InvalidOperationException>(() => run.AdvanceTo(1));
    }

    [Fact]
    public void PortableRankingsShareSelectedInputsAcrossCorrectionsAndExpiry()
    {
        var q = new DifferentialQuery<Offer, Item>();
        var plan = Plan()
            .WithRanking(q.RankByKey("first", "approved", x => x.Pool, x => x.From))
            .WithRanking(q.RankByKey("last", "approved", x => x.Pool, x => x.From,
                QuerySortDirection.Descending, QuerySortDirection.Descending))
            .WithRanking(q.RankByKey("raw", "all", x => x.Pool, x => x.From));
        var json = plan.Serialize();
        var restored = DifferentialPlan.Deserialize(json);
        Assert.Equal(3, restored.Version);
        Assert.Equal(json, restored.Serialize());
        Assert.Equal(["first", "last", "raw"], restored.Rankings.Select(r => r.Name));
        var run = new LatestDifferentialExecution<int, string, Offer, Item>(restored);
        var edits = run.Corrections<int, Offer>(Comparer<int>.Default, (_, edit) => edit);
        Offer one = new(1, "base", long.MinValue, 50, true, true,
            [new("x", false), new("x", false), new("hidden", true)]);
        run.Replace(one);
        run.Replace(one with { Owner = 2, Until = 80 });
        run.Replace(one with { Owner = 3, From = 0 });
        // Read for the first time after writes. No re-registration or replay is required.
        var first = run.Ranked<string>("first");
        var last = run.Ranked<string>("last");
        Assert.Equal(("x", 1), Assert.Single(first.Winners()));
        Assert.Equal(("x", 3), Assert.Single(last.Winners()));
        Assert.Equal([(2, 1), (3, 1)], first.LossCounts());
        Assert.Equal(2, run.Ranked<string>("raw").Winners().Count);
        edits.Replace(1, "base", 7, one with { Visible = false }, 0, 5);
        Assert.Equal(("x", 2), Assert.Single(first.Winners()));
        run.AdvanceTo(5);
        Assert.Equal(("x", 1), Assert.Single(first.Winners()));
        run.Remove(3, "base");
        Assert.Equal(("x", 2), Assert.Single(last.Winners()));
        run.AdvanceTo(50);
        Assert.Equal(("x", 2), Assert.Single(first.Winners()));
        Assert.Empty(first.LossCounts());
        run.AdvanceTo(80);
        Assert.Empty(first.Winners());
        Assert.Throws<ArgumentException>(() => run.Ranked<int>("first"));
        Assert.Throws<KeyNotFoundException>(() => run.Ranked<string>("missing"));
    }

    [Fact]
    public void RejectAmbiguousNamesBadBindingsAndVersionDowngrades()
    {
        var q = new DifferentialQuery<Offer, Item>();
        var rank = q.RankByKey("one", "approved", x => x.Pool, x => x.From);
        var original = Plan();
        var plan = original.WithRanking(rank);
        Assert.DoesNotContain("rankings", original.Serialize(), StringComparison.OrdinalIgnoreCase);
        Assert.Throws<ArgumentException>(() => plan.WithRanking(rank));
        Assert.Throws<ArgumentException>(() => original.WithRanking(rank with { Report = "missing" }));
        Assert.Throws<ArgumentException>(() => original.WithRanking(rank with { Name = "all" }));
        void Reject(DifferentialPlan bad) => Assert.Throws<ArgumentException>(
            () => new LatestDifferentialExecution<int, string, Offer, Item>(bad));
        Reject(plan with { Rankings = [rank with { Rank = q.Row(x => x.Owner) }] });
        Reject(plan with { Rankings = [rank with { Key = q.Row(x => x.Id) }] });
        Reject(plan with { Rankings = [rank with { Direction = (QuerySortDirection)99 }] });
        Reject(plan with { Rankings = [rank with { TieBreak = (QuerySortDirection)99 }] });
        Reject(plan with { Rankings = [] });
        Reject(plan with { Version = 2 });
        Assert.Throws<System.Text.Json.JsonException>(() =>
            DifferentialPlan.Deserialize((plan with { Version = 2 }).Serialize()));
        Assert.Throws<System.Text.Json.JsonException>(() =>
            DifferentialPlan.Deserialize((original with { Version = 3 }).Serialize()));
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
