using Cohesive.Relations.IR;

namespace Cohesive.Relations.Tests;

public sealed class IncrementalRelationTests
{
    sealed record Unit(string? Pool, int Id, bool Held);
    sealed record Load(int Id, string Carrier, bool Eligible, Unit[] Units);
    sealed record Reservation(long From, long Until, Load Load);
    sealed record Summary(string? Key, int Rows, int Owners, int Distinct, int Held);
    sealed record Shares(string Carrier, string? Pool, int Owners, int Shared);

    static DifferentialPlan Reports()
    {
        var q = new DifferentialQuery<Reservation, Unit>();
        var pool = q.Item(u => u.Pool);
        var id = q.Item(u => u.Id);
        var held = q.Item(u => u.Held);
        return q.Define(r => r.Load.Id, r => r.Load.Units,
        [
            new([new(pool)], [new("summary", [
                new("rows"), new("owners", CountDomain.Owners),
                new("distinct", CountDomain.Distinct, id), new("held", Filter: held)], [])]),
            new([new(q.Row(r => r.Load.Carrier)), new(pool)], [new("shares", [
                new("owners", CountDomain.Owners), new("shared", CountDomain.Shared, id)], [2, 3])],
                q.Row(r => r.Load.Eligible), Expr.Not(held))
        ], clock => r => r.From <= clock.Value && clock.Value < r.Until);
    }

    sealed record Asset([property: System.Text.Json.Serialization.JsonPropertyName("category")] string? Category,
        string? Name, string? Hold);
    sealed record Inventory(int Id, IReadOnlyList<Asset> Items);

    sealed record ByUnit(string Carrier, string? Pool, int Id, bool Held, int Rows);

    [Fact]
    public void PortableRankingOnClockedRowsUsesFilteredItemsBeforeThresholds()
    {
        var q = new DifferentialQuery<Reservation, Unit>();
        var plan = Reports().WithRanking(q.RankByKey("allocation", "shares", u => u.Id, r => r.From));
        var run = new DifferentialExecution<int, Reservation, Unit>(DifferentialPlan.Deserialize(plan.Serialize()));
        var allocation = run.Ranked<int>("allocation");
        var load = new Load(1, "a", true, [new("p", 4, false), new("q", 5, true)]);
        run.Replace(new(0, 20, load));
        run.Replace(new(1, 25, load with { Id = 2 }));
        Assert.Equal((4, 1), Assert.Single(allocation.Winners()));
        run.AdvanceTo(1);
        Assert.Equal((2, 1), Assert.Single(allocation.LossCounts()));
        run.AdvanceTo(20);
        Assert.Equal((4, 2), Assert.Single(allocation.Winners()));
        Assert.Empty(allocation.LossCounts());
        run.Remove(2);
        Assert.Empty(allocation.Winners());
    }

    [Fact]
    public void CachedOrderTracksLiveCountsAndSameKeyRecreationAcrossReports()
    {
        var run = new DifferentialExecution<int, Reservation, Unit>(Reports());
        var summary = run.Report<Summary>("summary");
        var shares = run.Report<Shares>("shares");
        void Put(int owner, long until, params Unit[] units) =>
            run.Replace(new(0, until, new(owner, "A", true, units)));
        Unit first = new("a", 1, false);
        Put(1, 5, first);
        var prior = summary.Snapshot();
        Assert.Equal(0, Assert.Single(shares.Snapshot(2)).Shared);
        Put(1, 5, first, first);
        Assert.Equal(2, Assert.Single(summary.Snapshot()).Rows);
        Put(2, 8, first);
        Put(3, 8, first);
        Assert.Equal(1, Assert.Single(shares.Snapshot(3)).Shared);
        run.AdvanceTo(5);
        Assert.Equal(0, Assert.Single(shares.Snapshot(3)).Shared);
        Assert.Equal(1, Assert.Single(shares.Snapshot(2)).Shared);
        Assert.Equal(1, Assert.Single(prior).Rows);
        run.AdvanceTo(8);
        Assert.Empty(summary.Snapshot());
        Assert.Empty(shares.Snapshot(2));
    }

    [Fact]
    public void MixedKeysRespectEachOrderingAndAllowLateRecordAndTupleBindings()
    {
        var q = new DifferentialQuery<Load, Unit>();
        var plan = q.Define(l => l.Id, l => l.Units, [
            new([new(q.Row(l => l.Carrier)), new(q.Item(u => u.Pool), nullPlacement: QueryNullPlacement.First),
                new(q.Item(u => u.Id), QuerySortDirection.Descending), new(q.Item(u => u.Held))],
                [new("units", [new("rows")], [])])
        ]);
        var run = new DifferentialExecution<int, Load, Unit>(DifferentialPlan.Deserialize(plan.Serialize()));
        run.Replace(new(1, "B", true, [new("x", 2, true), new("x", 1, true), new(null, 1, false)]));
        run.Replace(new(2, "A", true, [new("x", 3, true)]));
        run.Replace(new(3, "B", true, [new("x", 2, true), new("x", 2, false)]));
        var records = run.Report<ByUnit>("units");
        var tuples = run.Report<(string, string?, int, bool, int)>("units");
        ByUnit[] expected = [
            new("A", "x", 3, true, 1), new("B", null, 1, false, 1),
            new("B", "x", 2, false, 1), new("B", "x", 2, true, 2), new("B", "x", 1, true, 1)
        ];
        Assert.Equal(expected, records.Snapshot());
        Assert.Equal(expected.Select(x => (x.Carrier, x.Pool, x.Id, x.Held, x.Rows)), tuples.Snapshot());
        run.Remove(1);
        Assert.Equal([expected[0], expected[2], expected[3] with { Rows = 1 }], records.Snapshot());
    }

    [Fact]
    public void WarmValueKeySnapshotsOnlyNeedResultsAndFixedOverhead()
    {
        var q = new DifferentialQuery<Load, Unit>();
        var plan = q.Define(l => l.Id, l => l.Units, [
            new([new(q.Item(u => u.Id))], [new("units", [new("rows")], [])])
        ]);
        var run = new DifferentialExecution<int, Load, Unit>(plan);
        var report = run.Report<(int, int)>("units");
        const int size = 1024;
        run.Replace(new(1, "X", true, Enumerable.Range(0, size).Select(i => new Unit(null, i, true)).ToArray()));
        _ = report.Snapshot();
        long before = GC.GetAllocatedBytesForCurrentThread();
        var snapshot = report.Snapshot();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(size, snapshot.Count);
        // After the first read the sorted bucket array is reused. Allow fixed delegate overhead.
        Assert.True(bytes <= size * 2 * sizeof(int) + 2048, $"Snapshot allocated {bytes} bytes.");
    }

    [Fact]
    public void UnclockedPlanRetainsMappedPathsOrderAndFilteredDistinctCounts()
    {
        var q = new DifferentialQuery<Inventory, Asset>();
        var plan = q.Define(r => r.Id, r => r.Items, [
            new([new(q.Item(a => a.Category), QuerySortDirection.Descending, QueryNullPlacement.First)],
                [new("counts", [new("available", CountDomain.Distinct, q.Item(a => a.Name),
                    Expr.Eq(q.Item(a => a.Hold), Expr.Null()))], [])],
                q.AtLeast<Asset>(r => r.Items, 2))
        ]);
        var run = new DifferentialExecution<int, Inventory, Asset>(DifferentialPlan.Deserialize(plan.Serialize()));
        var output = run.Report<(string?, int)>("counts");
        run.Replace(new(1, [new("A", "x", "hold"), new(null, null, null), new("B", "y", null)]));
        Assert.Equal([(null, 0), ("B", 1), ("A", 0)], output.Snapshot());
        run.Replace(new(1, [new("A", "x", null)]));
        Assert.Empty(output.Snapshot());
        Assert.Throws<ArgumentException>(() => run.Report<(string, string)>("counts"));
    }

    [Fact]
    public void PersistedBranchControlsExecutionAndRejectsUnboundFields()
    {
        var plan = Reports();
        var dispatch = plan.Groups[1];
        var changed = plan with { Groups = [dispatch with { ItemFilter = null }] };
        var run = new DifferentialExecution<int, Reservation, Unit>(DifferentialPlan.Deserialize(changed.Serialize()));
        run.Replace(new(0, 2, new(1, "A", true, [new(null, 1, true)])));
        Assert.Equal(new Shares("A", null, 1, 0), Assert.Single(run.Report<Shares>("shares").Snapshot(2)));
        Assert.Throws<ArgumentException>(() => new DifferentialExecution<int, Reservation, Unit>(
            plan with { Owner = plan.Owner with { Binding = plan.Expand.ItemBinding } }));
        Assert.Throws<ArgumentException>(() => new DifferentialExecution<int, Reservation, Unit>(
            plan with { Groups = [dispatch, dispatch] }));
        Assert.Throws<ArgumentException>(() => new DifferentialExecution<int, Reservation, Unit>(
            plan with { Expand = plan.Expand with { Input = plan.Source.Id } }));
        Assert.Throws<System.Text.Json.JsonException>(() =>
            DifferentialPlan.Deserialize((plan with { Version = 2 }).Serialize()));
    }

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
        var json = Reports().Serialize();
        var saved = DifferentialPlan.Deserialize(json);
        Assert.Equal(json, saved.Serialize());
        var replay = new DifferentialExecution<int, Reservation, Unit>(saved);
        var replaySummary = replay.Report<Summary>("summary");
        var replayShares = replay.Report<Shares>("shares");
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
                replay.AdvanceTo(now);
            }
            else if (i % 7 == 0)
            {
                rows.Remove(id);
                live.Remove(id);
                replay.Remove(id);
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
                replay.Replace(rows[id] with { Load = load with { Units = input } });
                Array.Clear(input);
            }
            var active = rows.Values.Where(r => r.From <= now && now < r.Until)
                .SelectMany(r => r.Load.Units.Select(u => (r.Load, u))).ToArray();
            var expected = active.GroupBy(p => p.u.Pool).OrderBy(g => g.Key == null)
                .Select(g => new Summary(g.Key, g.Count(), g.Select(p => p.Load.Id).Distinct().Count(),
                    g.Select(p => p.u.Id).Distinct().Count(), g.Count(p => p.u.Held))).ToArray();
            Assert.Equal(expected, summary.Snapshot());
            Assert.Equal(expected, replaySummary.Snapshot());
            Assert.Equal(expected.Select(s => s.Owners), owners.Snapshot());
            foreach (int min in new[] { 2, 3 })
            {
                var eligible = active.Where(p => p.Load.Eligible && !p.u.Held)
                    .GroupBy(p => (p.Load.Carrier, p.u.Pool))
                    .OrderBy(g => g.Key.Carrier).ThenBy(g => g.Key.Pool == null)
                    .Select(g => new Shares(g.Key.Carrier, g.Key.Pool, g.Select(p => p.Load.Id).Distinct().Count(),
                        g.GroupBy(p => p.u.Id).Count(bucket => bucket.Select(p => p.Load.Id).Distinct().Count() >= min)));
                Assert.Equal(eligible, shares.Snapshot(min));
                Assert.Equal(eligible, replayShares.Snapshot(min));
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
