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
}
