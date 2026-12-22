using System.Text.Json.Serialization;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Tests;

public sealed class DifferentialFragmentTests
{
    sealed record Item(string Code, bool Hidden);
    sealed record Store([property: JsonPropertyName("store_id")] int Id, string Region, Item[] Items);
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
            new Dictionary<string, Expr> { ["public"] = q.Row(o => o.Published) });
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
            new Dictionary<string, Expr>(StringComparer.OrdinalIgnoreCase) { ["PUBLIC"] = q.Row(o => o.Published) }));
    }
}
