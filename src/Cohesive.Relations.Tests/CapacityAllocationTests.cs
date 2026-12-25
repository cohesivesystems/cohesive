namespace Cohesive.Relations.Tests;

public sealed class CapacityAllocationTests
{
    [Fact]
    public void CascadesAcrossAlternativesAndSplitsAfterWithdrawal()
    {
        var run = new CapacityAllocation<string, string>();
        run.SetDemand("A", 0, 1);
        run.SetDemand("B", 0, 1);
        run.Replace("A", 0, ["v", "u"]);
        run.Replace("B", 0, ["w", "v"]);
        run.Replace("C", 0, ["w"]);
        var saved = run.Awards();
        run.SetCapacity("u", 0);
        Assert.Equal([("v", "A"), ("w", "B")], run.Awards());
        Assert.Equal([("C", 1)], run.Shortages());
        run.Remove("B");
        Assert.Equal([("v", "A"), ("w", "C")], run.Awards());
        Assert.Empty(run.Shortages());
        Assert.Equal([("u", "A"), ("v", "B"), ("w", "C")], saved);
        run.SetCapacity("v", 2);
        run.Replace("B", long.MinValue, ["v", "v", "w"]);
        Assert.Equal([("v", "A"), ("v", "B"), ("w", "C")], run.Awards());
        Assert.Throws<ArgumentOutOfRangeException>(() => run.SetDemand("C", 1, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => run.SetCapacity("w", -1));
        Assert.Throws<ArgumentNullException>(() => run.Replace("B", 1, ["z", null!]));
        run.SetDemand("A", int.MaxValue, 2);
        Assert.Equal([("A", 1)], run.Shortages());
    }

    [Fact]
    public void PolicyCapturesPreferencesAndReleasesAnUnviableSet()
    {
        var run = new CapacityAllocation<string, string>();
        string[] choices = ["unknown", "z", "z", "b"];
        var preferred = AllocationPolicy<string>.Default.Prefer(choices);
        choices[1] = "a";
        run.SetPolicy("A", preferred.RequireAtLeast(2));
        run.SetDemand("A", 1, 2);
        run.Replace("A", 0, ["a", "z", "b"]);
        run.Replace("B", 0, ["z"]);
        var saved = run.Awards();
        run.SetCapacity("a", 0);
        run.SetCapacity("b", 0);
        Assert.Equal(("z", "B"), Assert.Single(run.Awards()));
        Assert.Equal(("A", 2), Assert.Single(run.Shortages()));
        Assert.Equal([("b", "A"), ("z", "A")], saved);
        run.SetPolicy("A", preferred);
        Assert.Equal(("z", "A"), Assert.Single(run.Awards()));
        run.Remove("A");
        run.SetDemand("A", 1, 1);
        run.Replace("A", 0, ["z", "unknown", "U"]);
        Assert.Equal([("unknown", "A"), ("z", "B")], run.Awards());
        Assert.Throws<ArgumentOutOfRangeException>(() => preferred.RequireAtLeast(-1));
        Assert.Throws<ArgumentNullException>(() => preferred.Prefer(["z", null!]));
        run.SetPolicy("A", AllocationPolicy<string>.Default);
        Assert.Equal([("U", "A"), ("z", "B")], run.Awards());
    }

    [Fact]
    public void MixedEditsMatchIndependentGreedyScan()
    {
        var run = new CapacityAllocation<int, int>();
        var rng = new Random(3802);
        Dictionary<int, (long Rank, int[] Keys)> rows = [];
        int[] slots = Enumerable.Repeat(1, 12).ToArray();
        int[] limits = Enumerable.Repeat(int.MaxValue, 16).ToArray();
        int[] priority = new int[16];
        int[] minimum = new int[16];
        int[][] preferred = Enumerable.Range(0, 16).Select(_ => Array.Empty<int>()).ToArray();
        for (int i = 0; i < 1000; i++)
        {
            int id = rng.Next(16), unit = rng.Next(12);
            switch (rng.Next(6))
            {
                case 0:
                    slots[unit] = rng.Next(4);
                    run.SetCapacity(unit, slots[unit]);
                    break;
                case 1:
                    priority[id] = rng.Next(-2, 3);
                    limits[id] = rng.Next(6);
                    run.SetDemand(id, priority[id], limits[id]);
                    break;
                case 2:
                    rows.Remove(id);
                    run.Remove(id);
                    break;
                case 3:
                    minimum[id] = rng.Next(4);
                    preferred[id] = [unit, rng.Next(12), unit];
                    run.SetPolicy(id, AllocationPolicy<int>.Default.RequireAtLeast(minimum[id]).Prefer(preferred[id]));
                    break;
                default:
                    int[] input = Enumerable.Range(0, rng.Next(7)).Select(_ => rng.Next(12)).ToArray();
                    rows[id] = (rng.Next(4), input.Distinct().Order().ToArray());
                    run.Replace(id, rows[id].Rank, input);
                    Array.Fill(input, -1);
                    break;
            }
            var free = slots.ToArray();
            List<(int, int)> expected = [], missing = [];
            foreach (var owner in rows.Keys.OrderByDescending(o => priority[o]).ThenBy(o => rows[o].Rank).ThenBy(o => o))
            {
                var keys = rows[owner].Keys;
                var wins = preferred[owner].Intersect(keys).Union(keys).Where(k => free[k] > 0).Take(limits[owner]).ToArray();
                if (wins.Length < minimum[owner]) wins = [];
                foreach (var key in wins)
                {
                    free[key]--;
                    expected.Add((key, owner));
                }
                int deficit = Math.Min(keys.Length, limits[owner]) - wins.Length;
                if (deficit > 0) missing.Add((owner, deficit));
            }
            Assert.Equal(expected.Order(), run.Awards());
            Assert.Equal(missing.Order(), run.Shortages());
        }
    }

    [Fact]
    public void AtomicProposalsUseFirstPreferenceAndPreserveNeed()
    {
        var run = new CapacityAllocation<string, string>();
        string[] pair = ["a", "z", "a"];
        run.SetAtomicProposals("A", [pair, ["c", "d"]]);
        pair[0] = "x";
        run.SetDemand("A", 1, 3);
        run.SetPolicy("A", AllocationPolicy<string>.Default.Prefer(["z", "c", "b"]));
        run.Replace("A", 0, ["a", "b", "c", "d", "z"]);
        Assert.Equal([("a", "A"), ("b", "A"), ("z", "A")], run.Awards());
        run.SetEligible("A", "a", false);
        Assert.Equal([("b", "A"), ("c", "A"), ("d", "A")], run.Awards());
        run.Remove("A");
        run.Replace("A", 0, ["a", "b", "c", "z"]);
        Assert.Equal(("b", "A"), Assert.Single(run.Awards()));
        Assert.Equal(("A", 2), Assert.Single(run.Shortages()));
        Assert.Throws<ArgumentException>(() => run.SetAtomicProposals("A", [["a"], ["a", "z"]]));
        run.SetEligible("A", "a", true);
        Assert.Equal([("a", "A"), ("b", "A"), ("z", "A")], run.Awards());
        run.SetAtomicProposals("A", []);
        Assert.Equal([("b", "A"), ("c", "A"), ("z", "A")], run.Awards());
    }

    [Fact]
    public void FailedProposalsAndMinimumReleaseEveryResource()
    {
        var run = new CapacityAllocation<int, int>();
        run.SetResources(1, [1, 1, 2]);
        run.SetResources(2, [1]);
        run.SetResources(3, [1, 2]);
        run.SetResourceCapacity(1, 1);
        run.SetResourceCapacity(2, 1);
        run.SetAtomicProposals(1, [[1, 2]]);
        run.Replace(1, 0, [1, 2, 3]);
        run.Replace(2, 1, [3]);
        Assert.Equal((3, 1), Assert.Single(run.Awards()));
        run.SetPolicy(1, AllocationPolicy<int>.Default.RequireAtLeast(2));
        Assert.Equal((3, 2), Assert.Single(run.Awards()));
        run.SetResourceCapacity(1, 2);
        Assert.Equal([(1, 1), (2, 1)], run.Awards());
        Assert.Throws<ArgumentOutOfRangeException>(() => run.SetResourceCapacity(1, -1));
        run.SetResourceCapacity(2, 0);
        Assert.Empty(run.Awards());
    }

    [Fact]
    public void MovingAResourceBridgeRepairsBothSidesAndWithdrawalFreesSlots()
    {
        var run = new CapacityAllocation<string, string>();
        run.SetResourceCapacity("old", 1);
        run.SetResourceCapacity("new", 1);
        string[] links = ["old"];
        run.SetResources("x", links);
        links[0] = "new";
        run.SetResources("y", ["old"]);
        run.SetResources("z", ["new"]);
        run.Replace("A", 0, ["x"]);
        run.Replace("B", 1, ["y"]);
        run.Replace("C", 2, ["z"]);
        var saved = run.Awards();
        run.SetResources("x", ["new"]);
        Assert.Equal([("x", "A"), ("y", "B")], run.Awards());
        Assert.Equal([("x", "A"), ("z", "C")], saved);
        Assert.Throws<ArgumentNullException>(() => run.SetResources("x", ["old", null!]));
        run.Remove("A");
        Assert.Equal([("y", "B"), ("z", "C")], run.Awards());
        run.Replace("A", 0, ["x"]);
        run.SetResources("x", []);
        Assert.Equal(3, run.Awards().Count);
    }
}
