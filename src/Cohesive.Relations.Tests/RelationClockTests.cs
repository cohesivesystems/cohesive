using Cohesive.Relations.IR;

namespace Cohesive.Relations.Tests;

public sealed class RelationClockTests
{
    sealed record Booking(long From, long Until, string Depot);

    sealed record Slot([property: System.Text.Json.Serialization.JsonPropertyName("starts_at")] long Start,
        long End, string[] Items);

    [Fact]
    public void NamedClockSurvivesCanonicalQueryAndMappedEndpointsUseCapturedRows()
    {
        var query = RelationQuery.Expression();
        var now = query.Clock("cutoff");
        var active = query.Source<Slot>().Where(s => s.Start <= now.Value && now.Value < s.End);
        var plan = active.CompileWindow(now);
        var result = query.BuildQuery(new("live"), new("Live"), query.Rows(active));
        Assert.True(result.Validation.IsValid);
        Assert.Equal(now.Parameter.Id, Assert.Single(result.Definition.Body.Parameters).Id);
        Assert.Single(result.Definition.Body.Nodes.OfType<FilterQueryNode>());
        List<string?> changes = [];
        var live = plan.Open<string>((_, row) => changes.Add(row?.Items[0]),
            row => row with { Items = [.. row.Items] });
        var slot = new Slot(5, 8, ["original"]);
        live.Replace("a", slot);
        slot.Items[0] = "changed";
        Assert.Throws<ArgumentOutOfRangeException>(() => live.Replace("a", slot with { End = 5 }));
        live.AdvanceTo(5);
        live.AdvanceTo(8);
        Assert.Equal(["original", null], changes);
    }

    [Fact]
    public void ClockIsAParameterAndWindowUsesSymbolicBounds()
    {
        var query = RelationQuery.Expression();
        var clock = query.Clock("dispatch");
        var plan = query.Source<Booking>().Where(b => b.From <= clock.Value && clock.Value < b.Until)
            .CompileWindow(clock);
        Assert.Equal(new ParameterExpr("dispatch"), plan.Match.Point);
        Assert.Equal(TemporalBoundaryInclusion.Inclusive,
            Assert.IsType<ExpressionTemporalIntervalBound>(plan.Match.Interval.Lower).Inclusion);
        var groups = new IncrementalGroups<int, Booking, string>(b => b.Depot);
        var owners = groups.CountOwners();
        var live = plan.Open<int>((key, b) => groups.Replace(key, b is null ? null : [b]), b => b);
        var random = new Random(1729);
        Dictionary<int, Booking> rows = [];
        for (int i = 0; i < 1000; i++)
        {
            int id = random.Next(40);
            if (i % 4 == 0)
                live.AdvanceTo(live.Tick + random.Next(6));
            else if (i % 5 == 0)
            {
                rows.Remove(id);
                live.Replace(id, null);
            }
            else
            {
                long start = live.Tick + random.Next(-10, 10);
                rows[id] = new(start, start + random.Next(1, 25), random.Next(4).ToString());
                live.Replace(id, rows[id]);
            }
            var expected = rows.Values.Where(b => b.From <= live.Tick && live.Tick < b.Until)
                .GroupBy(b => b.Depot).Select(g => (g.Key, g.Count())).OrderBy(x => x.Key);
            Assert.Equal(expected, groups.Snapshot((key, g) => (key, g[owners]), StringComparer.Ordinal));
            Assert.Equal(rows.Values.Count(b => b.Until > live.Tick), live.BoundaryCount);
        }
    }

    [Fact]
    public void EquivalentComparisonsAndIndependentClocks()
    {
        var query = RelationQuery.Expression();
        var now = query.Clock();
        var plan = query.Source<Booking>().Where(b => b.Until > now.Value && now.Value >= b.From).CompileWindow(now);
        List<string?> changes = [];
        var first = plan.Open<int>((_, b) => changes.Add(b?.Depot), b => b, long.MinValue);
        var second = plan.Open<int>((_, _) => Assert.Fail(), b => b);
        first.Replace(1, new(-1, long.MaxValue, "A"));
        first.AdvanceTo(-1);
        first.AdvanceTo(long.MaxValue);
        Assert.Equal(["A", null], changes);
        Assert.Equal(0, second.Tick);
        Assert.Equal(0, second.BoundaryCount);
    }

    [Fact]
    public void CannotDropFiltersOrConfuseClocks()
    {
        var query = RelationQuery.Expression();
        var now = query.Clock();
        var other = query.Clock("other");
        var source = query.Source<Booking>();
        var active = source.Where(b => b.From <= now.Value && now.Value < b.Until);
        Assert.Throws<ArgumentException>(() => active.CompileWindow(RelationQuery.Expression().Clock()));
        Assert.Throws<NotSupportedException>(() => active.CompileWindow(other));
        Assert.Throws<NotSupportedException>(() => source.Where(b => b.From <= now.Value && other.Value < b.Until).CompileWindow(now));
        Assert.Throws<NotSupportedException>(() => source.Where(b => b.From <= now.Value && now.Value <= b.Until).CompileWindow(now));
        Assert.Throws<NotSupportedException>(() => active.Where(b => b.From <= now.Value && now.Value < b.Until).CompileWindow(now));
    }
}
