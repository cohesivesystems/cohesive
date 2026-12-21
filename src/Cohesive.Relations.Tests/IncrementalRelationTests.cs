namespace Cohesive.Relations.Tests;

public sealed class IncrementalRelationTests
{
    sealed record Unit(string? Pool, int Id, bool Held);
    sealed record Load(int Id, string Carrier, bool Eligible, Unit[] Units);
    sealed record Reservation(long From, long Until, Load Load);
    sealed record Summary(string? Key, int Rows, int Owners, int Distinct, int Held);
    sealed record Shares(string Carrier, string? Pool, int Owners, int Shared);

    [Fact]
    public void DifferentialReportsMatchRecomputationAtEveryClockAndSourceEdit()
    {
        var q = RelationQuery.Expression();
        var clock = q.Clock();
        var live = q.Source<Reservation>().Where(r => r.From <= clock.Value && clock.Value < r.Until)
            .Differentiate(clock, r => r.Load.Id);
        var loads = live.Rows.Select(r => r.Load);
        var groups = loads.SelectMany(l => l.Units).GroupBy((_, u) => u.Pool);
        var summary = groups.Select((pool, g) => new Summary(pool, g.Count(), g.CountOwners(),
            g.CountDistinct(u => u.Id), g.CountWhere(u => u.Held)));
        var owners = groups.Select((pool, g) => g.CountOwners());
        var shares = loads.Where(l => l.Eligible).SelectMany(l => l.Units).Where(u => !u.Held)
            .GroupBy((l, u) => ValueTuple.Create(l.Carrier, u.Pool),
                GroupOrder<(string, string?)>.By(k => k.Item1).ThenBy(k => k.Item2))
            .Select((key, g) => new Shares(key.Item1, key.Item2, g.CountOwners(), g.CountShared(u => u.Id)), 2, 3);
        Assert.Throws<ArgumentOutOfRangeException>(() => shares.Snapshot(4));
        var random = new Random(793);
        Dictionary<int, Reservation> rows = [];
        long now = 0;
        for (int i = 0; i < 1200; i++)
        {
            var id = random.Next(24);
            if (i % 6 == 0)
            {
                now += random.Next(4);
                live.AdvanceTo(now);
            }
            else if (i % 7 == 0)
            {
                rows.Remove(id);
                live.Remove(id);
            }
            else
            {
                long start = now + random.Next(-10, 12);
                var units = Enumerable.Range(0, random.Next(7)).Select(_ =>
                    new Unit(random.Next(2) == 0 ? "P" : null, random.Next(3), random.Next(4) == 0)).ToArray();
                var load = new Load(id, random.Next(2) == 0 ? "X" : "Y", random.Next(4) != 0, units);
                rows[id] = new(start, start + random.Next(1, 32), load);
                var input = units.ToArray();
                live.Replace(rows[id] with { Load = load with { Units = input } });
                Array.Clear(input);
            }
            var active = rows.Values.Where(r => r.From <= now && now < r.Until)
                .SelectMany(r => r.Load.Units.Select(u => (r.Load, u))).ToArray();
            var expected = active.GroupBy(p => p.u.Pool).OrderBy(g => g.Key == null)
                .Select(g => new Summary(g.Key, g.Count(), g.Select(p => p.Load.Id).Distinct().Count(),
                    g.Select(p => p.u.Id).Distinct().Count(), g.Count(p => p.u.Held))).ToArray();
            Assert.Equal(expected, summary.Snapshot());
            Assert.Equal(expected.Select(s => s.Owners), owners.Snapshot());
            foreach (int min in new[] { 2, 3 })
            {
                var eligible = active.Where(p => p.Load.Eligible && !p.u.Held)
                    .GroupBy(p => (p.Load.Carrier, p.u.Pool))
                    .OrderBy(g => g.Key.Carrier).ThenBy(g => g.Key.Pool == null)
                    .Select(g => new Shares(g.Key.Carrier, g.Key.Pool, g.Select(p => p.Load.Id).Distinct().Count(),
                        g.GroupBy(p => p.u.Id).Count(bucket => bucket.Select(p => p.Load.Id).Distinct().Count() >= min)));
                Assert.Equal(eligible, shares.Snapshot(min));
            }
            Assert.Equal(rows.Values.Count(r => r.Until > now), live.BoundaryCount);
        }
    }

    [Fact]
    public void FailedSelectionCannotPublishOnlyTheFirstReport()
    {
        var source = RelationQuery.Expression().Source<Load>().Differentiate(l => l.Id);
        var totals = source.Rows.GroupBy(l => l.Carrier).Select((carrier, g) => ValueTuple.Create(carrier, g.Count()));
        var eligible = source.Rows.Where(l => l.Eligible).GroupBy(l => l.Units[0].Id)
            .Select((key, g) => key);
        source.Replace(new(1, "A", true, [new("P", 7, false)]));
        Assert.Throws<IndexOutOfRangeException>(() => source.Replace(new(1, "B", true, [])));
        Assert.Equal(("A", 1), Assert.Single(totals.Snapshot()));
        Assert.Equal(7, Assert.Single(eligible.Snapshot()));
        source.Replace(new(1, "B", false, []));
        Assert.Empty(eligible.Snapshot());
        Assert.Equal(("B", 1), Assert.Single(totals.Snapshot()));
        Assert.Throws<InvalidOperationException>(() => source.Rows.GroupBy(l => l.Carrier));
        Assert.Throws<InvalidOperationException>(() => source.AdvanceTo(1));
    }

    [Fact]
    public void TimersAndReadsDoNotReevaluateSelectors()
    {
        var q = RelationQuery.Expression();
        var clock = q.Clock();
        var live = q.Source<Reservation>().Where(r => r.From <= clock.Value && clock.Value < r.Until)
            .Differentiate(clock, r => r.Load.Id);
        var probe = new Probe();
        var report = live.Rows.GroupBy(r => probe.Read(r.Load)).Select((key, g) => key);
        var load = new Load(1, "A", true, []);
        live.Replace(new(1, 5, load));
        Assert.Throws<ArgumentOutOfRangeException>(() => live.Replace(new(4, 4, load)));
        Assert.Empty(report.Snapshot());
        live.AdvanceTo(1);
        var saved = report.Snapshot();
        live.AdvanceTo(5);
        Assert.Empty(report.Snapshot());
        Assert.Equal("A", Assert.Single(saved));
        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public void RejectedProjectionDoesNotLeaveSelectorsBehind()
    {
        var source = RelationQuery.Expression().Source<Load>().Differentiate(l => l.Id);
        var group = source.Rows.GroupBy(l => l.Carrier);
        var counts = group.Select((key, g) => g.Count());
        Assert.Throws<ArgumentException>(() => group.Select((key, g) =>
            g.CountDistinct(l => l.Units[0].Id) + g.CountShared(l => l.Id), 2, 2));
        source.Replace(new(1, "A", true, []));
        Assert.Equal(1, Assert.Single(counts.Snapshot()));
    }

    sealed class Probe
    {
        public int Calls { get; private set; }
        public string Read(Load row)
        {
            Calls++;
            return row.Carrier;
        }
    }
}
