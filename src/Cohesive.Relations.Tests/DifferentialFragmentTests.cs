using System.Linq.Expressions;
using System.Text.Json.Serialization;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Tests;

public sealed class DifferentialFragmentTests
{
    sealed record Item(string Code, bool Hidden);
    sealed record Store([property: JsonPropertyName("store_id")] int Id, string Region, Item[] Items, bool Published = false);
    sealed record Offer([property: JsonPropertyName("nested")] Store Store, string Id, long From, long Until, bool Published);
    sealed record Total(string Region, int Owners, int Codes, int Visible);

    static DifferentialFragment<Store, Item> Fragment()
    {
        var q = new DifferentialQuery<Store, Item>();
        var visible = Expr.Not(q.Item(i => i.Hidden));
        DifferentialReport Report(string name) => new(name, [
            new("owners", CountDomain.Owners), new("codes", CountDomain.Distinct, q.Item(i => i.Code)),
            new("visible", Filter: visible)], []);
        return q.Fragment(s => s.Id, s => s.Items,
        [
            new([new(q.Row(s => s.Region))], [Report("preview"), Report("public")],
                q.AtLeast(s => s.Items, 1), visible)
        ]);
    }

    [Fact]
    public void RankedChildrenReuseTheNamedBranchAndOriginalClock()
    {
        var q = new DifferentialQuery<Offer, Item>();
        var plan = q.DefineLatest(Fragment(), o => o.Store, o => o.Id,
            c => o => o.From <= c.Value && c.Value < o.Until,
            eligible: new Dictionary<string, Expression<Func<Offer, bool>>> { ["public"] = o => o.Published },
            afterSelection: new Dictionary<string, Expression<Func<Offer, bool>>> { ["public"] = o => o.Store.Published });
        var run = new LatestDifferentialExecution<int, string, Offer, Item>(DifferentialPlan.Deserialize(plan.Serialize()));
        var items = run.SelectedItems("public");
        var ranked = items.RankByKey(i => i.Code, o => o.From);
        var unfiltered = run.SelectedRows("public").SelectMany(o => o.Store.Items).RankByKey(i => i.Code, o => o.From);
        var edits = run.Corrections<int, Store>(Comparer<int>.Default, (o, store) => o with { Store = store });
        Store store = new(1, "west", [new("a", false), new("hidden", true)], true);
        run.Replace(new(store, "base", 0, 90, true));
        Assert.Throws<InvalidOperationException>(() => items.RankByKey(i => i.Code, o => o.From));
        Assert.Throws<KeyNotFoundException>(() => run.SelectedItems("missing"));
        Assert.Single(ranked.Winners());
        Assert.Equal(2, unfiltered.Winners().Count);
        run.Replace(new(store with { Id = 2 }, "other", 1, 80, true));
        run.Replace(new(store with { Published = false }, "new", 2, 10, true));
        run.AdvanceTo(2);
        Assert.Equal(("a", 2), Assert.Single(ranked.Winners()));
        Assert.Empty(ranked.LossCounts());
        edits.Replace(1, "base", 1, store, 8, 40);
        run.AdvanceTo(10);
        Assert.Equal(("a", 1), Assert.Single(ranked.Winners()));
        Assert.Equal((2, 1), Assert.Single(ranked.LossCounts()));
        run.Remove(1, "base");
        Assert.Empty(ranked.LossCounts());
        Assert.Equal(("a", 2), Assert.Single(ranked.Winners()));
    }

    [Fact]
    public void ReuseAcrossThreePoliciesPreservesAliasesAndIsolatesState()
    {
        var fragment = Fragment();
        var original = fragment.Plan.Serialize();
        var direct = new DifferentialExecution<int, Store, Item>(fragment.Plan);
        var q = new DifferentialQuery<Offer, Item>();
        var timed = q.Define(fragment, o => o.Store, c => o => o.From <= c.Value && c.Value < o.Until);
        var scheduled = new DifferentialExecution<int, Offer, Item>(DifferentialPlan.Deserialize(timed.Serialize()));
        var ranked = q.DefineLatest(fragment, o => o.Store, o => o.Id,
            c => o => o.From <= c.Value && c.Value < o.Until,
            new Dictionary<string, Expression<Func<Offer, bool>>> { ["public"] = o => o.Published });
        Assert.Equal(2, ranked.Groups.Length);
        var latest = new LatestDifferentialExecution<int, string, Offer, Item>(
            DifferentialPlan.Deserialize(ranked.Serialize()));
        static IncrementalReport<Total> Public(IDifferentialReports run) => run.Report<Total>("public");
        var current = Public(direct);
        var active = Public(scheduled);
        var published = Public(latest);
        var preview = latest.Report<Total>("preview");
        Store store = new(7, "west", [new("a", false), new("a", false), new("b", true)]);
        Offer first = new(store, "A", 0, 10, true);
        Offer next = new(store with { Region = "east" }, "B", 2, 6, false);
        direct.Replace(store);
        scheduled.Replace(next);
        latest.Replace(first);
        latest.Replace(next);
        Assert.Empty(active.Snapshot());
        scheduled.AdvanceTo(2);
        latest.AdvanceTo(2);
        Total west = new("west", 1, 1, 2), east = new("east", 1, 1, 2);
        Assert.Equal(west, Assert.Single(current.Snapshot()));
        Assert.Equal(east, Assert.Single(active.Snapshot()));
        Assert.Equal(west, Assert.Single(published.Snapshot()));
        Assert.Equal(east, Assert.Single(preview.Snapshot()));
        latest.Replace(next with { Published = true, Store = store with { Items = [] } });
        Assert.Empty(published.Snapshot());
        latest.Remove(7, "B");
        Assert.Equal(west, Assert.Single(published.Snapshot()));
        Assert.Equal(original, fragment.Plan.Serialize());
        Assert.Single(fragment.Plan.Groups);
    }

    [Fact]
    public void UnknownPolicyCannotSilentlyAdmitEveryCandidate()
    {
        var q = new DifferentialQuery<Offer, Item>();
        Assert.Throws<ArgumentException>(() => q.DefineLatest(Fragment(), o => o.Store, o => o.Id,
            c => o => o.From <= c.Value && c.Value < o.Until,
            new Dictionary<string, Expression<Func<Offer, bool>>>(StringComparer.OrdinalIgnoreCase) { ["PUBLIC"] = o => o.Published }));
    }

    [Fact]
    public void SameNamedInnerAndOuterFlagsRemainDistinctAfterRoundTrip()
    {
        var q = new DifferentialQuery<Offer, Item>();
        var plan = q.DefineLatest(Fragment(), o => o.Store, o => o.Id,
            c => o => o.From <= c.Value && c.Value < o.Until,
            new Dictionary<string, Expression<Func<Offer, bool>>>
            {
                ["preview"] = o => o.Published && !o.Store.Published,
                ["public"] = o => o.Store.Published
            });
        var run = new LatestDifferentialExecution<int, string, Offer, Item>(DifferentialPlan.Deserialize(plan.Serialize()));
        var preview = run.Report<Total>("preview");
        var published = run.Report<Total>("public");
        var store = new Store(1, "west", [new("a", false)]);
        run.Replace(new(store, "A", 0, 5, true));
        Assert.Single(preview.Snapshot());
        Assert.Empty(published.Snapshot());
        run.Replace(new(store with { Published = true }, "A", 0, 5, false));
        Assert.Empty(preview.Snapshot());
        Assert.Single(published.Snapshot());
    }

    [Fact]
    public void BooleanEqualitySurvivesRoundTripAndTracksParentAndItemEdits()
    {
        var q = new DifferentialQuery<Store, Item>();
        var hidden = q.Item(i => i.Hidden);
        var published = q.Row(s => s.Published);
        var fragment = q.Fragment(s => s.Id, s => s.Items,
        [
            new([new(q.Row(s => s.Region))], [new("public", [
                new("owners", CountDomain.Owners),
                new("codes", CountDomain.Distinct, q.Item(i => i.Code)),
                new("visible", Filter: Expr.Eq(Expr.Const(false), hidden))], [])],
                ParentFilter: Expr.Eq(published, Expr.Const(true)),
                ItemFilter: Expr.Eq(hidden, Expr.Const(false)))
        ]);
        var run = new DifferentialExecution<int, Store, Item>(DifferentialPlan.Deserialize(fragment.Plan.Serialize()));
        var totals = run.Report<Total>("public");
        var store = new Store(1, "west", [new("a", false), new("b", true)]);
        run.Replace(store);
        Assert.Empty(totals.Snapshot());
        run.Replace(store with { Published = true });
        Assert.Equal(new Total("west", 1, 1, 1), Assert.Single(totals.Snapshot()));
        run.Replace(store with { Published = true, Items = [new("a", true)] });
        Assert.Empty(totals.Snapshot());
    }

    [Fact]
    public void RankedEligibilityComparesOuterAndNestedFlagsBeforeChoosingWinner()
    {
        var q = new DifferentialQuery<Offer, Item>();
        var plan = q.DefineLatest(Fragment(), o => o.Store, o => o.Id,
            c => o => o.From <= c.Value && c.Value < o.Until,
            new Dictionary<string, Expression<Func<Offer, bool>>>
            {
                ["public"] = o => o.Published == o.Store.Published
            });
        var run = new LatestDifferentialExecution<int, string, Offer, Item>(DifferentialPlan.Deserialize(plan.Serialize()));
        var report = run.Report<Total>("public");
        var store = new Store(1, "west", [new("a", false)]);
        run.Replace(new(store, "A", 0, 5, false));
        var next = new Offer(store with { Region = "east" }, "B", 1, 4, true);
        run.Replace(next);
        run.AdvanceTo(1);
        Assert.Equal("west", Assert.Single(report.Snapshot()).Region);
        run.Replace(next with { Store = next.Store with { Published = true } });
        Assert.Equal("east", Assert.Single(report.Snapshot()).Region);
    }

    [Fact]
    public void BooleanEqualityDoesNotCoerceStringFields()
    {
        var q = new DifferentialQuery<Store, Item>();
        var group = Fragment().Plan.Groups[0] with { ItemFilter = Expr.Eq(q.Item(i => i.Code), Expr.Const(false)) };
        var plan = q.Fragment(s => s.Id, s => s.Items, [group]).Plan;
        Assert.Throws<NotSupportedException>(() => new DifferentialExecution<int, Store, Item>(plan));
    }

    [Fact]
    public void InvalidPoliciesFailAtBindWithReportAndParameter()
    {
        var q = new DifferentialQuery<Offer, Item>();
        void Reject(Expression<Func<Offer, bool>> predicate)
        {
            var ex = Assert.Throws<ArgumentException>("eligible", () => q.DefineLatest(Fragment(),
                o => o.Store, o => o.Id, c => o => o.From <= c.Value && c.Value < o.Until,
                new Dictionary<string, Expression<Func<Offer, bool>>> { ["public"] = predicate }));
            Assert.Contains("public", ex.Message);
        }
        Reject(null!);
        Reject(_ => true);
        Reject(o => o.Store.Items[0].Hidden);
        Reject(o => o.Published || o.Store.Published);
    }

    [Fact]
    public void RejectDuplicateReportsAndNullGroupsAtFragmentCreation()
    {
        var q = new DifferentialQuery<Store, Item>();
        var group = Fragment().Plan.Groups.Single();
        void Reject(params DifferentialGroup[] groups) =>
            Assert.Throws<ArgumentException>("groups", () => q.Fragment(s => s.Id, s => s.Items, groups));
        Reject(group, group);
        Reject(group with { Reports = [group.Reports[0], group.Reports[0]] });
        Reject(group, null!);
        Reject(group with { Reports = [null!] });
    }

    [Fact]
    public void AfterSelectionSplitsReportsAndRetainsTheNestedParentFilter()
    {
        var q = new DifferentialQuery<Offer, Item>();
        var plan = q.DefineLatest(Fragment(), o => o.Store, o => o.Id,
            c => o => o.From <= c.Value && c.Value < o.Until,
            afterSelection: new Dictionary<string, Expression<Func<Offer, bool>>> { ["public"] = o => o.Published });
        Assert.Equal(2, plan.Groups.Length);
        var run = new LatestDifferentialExecution<int, string, Offer, Item>(DifferentialPlan.Deserialize(plan.Serialize()));
        var preview = run.Report<Total>("preview");
        var published = run.Report<Total>("public");
        var edits = run.Corrections<string, Offer>(StringComparer.Ordinal, (basis, edit) =>
            basis with { Published = edit.Published, Store = edit.Store });
        var store = new Store(1, "west", [new("a", false)]);
        run.Replace(new(store, "A", 0, 9, true));
        var next = new Offer(store with { Region = "east" }, "B", 1, 6, false);
        run.Replace(next);
        run.AdvanceTo(2);
        Assert.Empty(published.Snapshot());
        Assert.Equal("east", Assert.Single(preview.Snapshot()).Region);
        edits.Replace(1, "B", "r", next with { Published = true }, 2, 5);
        Assert.Equal("east", Assert.Single(published.Snapshot()).Region);
        edits.Replace(1, "B", "r", next with { Published = true, Store = store with { Items = [] } }, 2, 5);
        Assert.Empty(published.Snapshot());
        run.AdvanceTo(6);
        Assert.Equal("west", Assert.Single(published.Snapshot()).Region);
    }

    [Fact]
    public void UnknownAndUnsupportedAfterSelectionPredicatesFailWhenBound()
    {
        var q = new DifferentialQuery<Offer, Item>();
        void Reject(string name, Expression<Func<Offer, bool>> test)
        {
            var error = Assert.Throws<ArgumentException>("afterSelection", () =>
                q.DefineLatest(Fragment(), o => o.Store, o => o.Id,
                    c => o => o.From <= c.Value && c.Value < o.Until,
                    afterSelection: new Dictionary<string, Expression<Func<Offer, bool>>> { [name] = test }));
            Assert.Contains(name, error.Message);
        }
        Reject("unknown", o => o.Published);
        Reject("public", null!);
        Reject("public", o => o.Published || o.Store.Published);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("owner")]
    [InlineData("from")]
    [InlineData("until")]
    public void CorrectionsCannotRewriteRankingIdentityOrInterval(string change)
    {
        var q = new DifferentialQuery<Offer, Item>();
        var plan = q.DefineLatest(Fragment(), o => o.Store, o => o.Id, c => o => o.From <= c.Value && c.Value < o.Until);
        var run = new LatestDifferentialExecution<int, string, Offer, Item>(plan);
        var edits = run.Corrections<string, string>(StringComparer.Ordinal, (basis, field) => field switch
        {
            "owner" => basis with { Store = basis.Store with { Id = 2 } },
            "id" => basis with { Id = "B" },
            "from" => basis with { From = 1 },
            _ => basis with { Until = 7 }
        });
        run.Replace(new(new(1, "west", [new("x", false)]), "A", 0, 5, true));
        Assert.Throws<InvalidOperationException>(() => edits.Replace(1, "A", "e", change, 0, 3));
        Assert.Throws<InvalidOperationException>(() => run.AdvanceTo(4));
    }
}
