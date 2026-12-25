using Cohesive.Relations.Execution;

namespace Cohesive.Relations.Tests;

public sealed class AllocationStrategyTests
{
    [Fact]
    public void OrderedOptionsComposeAndRestoreTheLatestStandingRule()
    {
        var run = new CapacityAllocation<int, string>();
        string[] pair = ["b", "c", "b"];
        var strategy = AllocationStrategy<string>.Default
            .FirstFeasible([pair, ["a", "b"]], required: true)
            .FirstFeasible([["d"], ["e"]])
            .Require(keys => keys.Contains("d"))
            .Require(keys => keys.Count == 3);
        pair[0] = "unknown";
        run.SetStrategy(1, strategy);
        run.Replace(1, 0, ["a", "b", "c", "d", "e"]);
        run.SetAtomicProposals(1, [["a", "missing"]]);
        Assert.Equal([("b", 1), ("c", 1), ("d", 1)], run.Awards());
        run.SetEligible(1, "c", false);
        Assert.Equal([("a", 1), ("b", 1), ("d", 1)], run.Awards());
        run.SetCapacity("d", 0);
        Assert.Empty(run.Awards());
        run.SetStrategy(1, AllocationStrategy<string>.Default);
        Assert.Equal([("b", 1), ("e", 1)], run.Awards());
        Assert.Throws<ArgumentException>(() => strategy.FirstFeasible([["z", "a"]]));
        Assert.Throws<ArgumentException>(() => strategy.FirstFeasible([[]]));
        Assert.Same(strategy, strategy.FirstFeasible([], required: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedBatchAndRejectedOwnerReturnAllResourceSlots(bool custom)
    {
        var run = new CapacityAllocation<int, int>();
        run.SetResources(1, [9]);
        run.SetResources(2, [9]);
        run.SetResources(3, [9]);
        run.SetResourceCapacity(9, 2);
        run.SetPolicy(1, AllocationPolicy<int>.Default.Prefer([3]));
        var strategy = custom
            ? AllocationStrategy<int>.Custom(turn =>
            {
                Assert.Equal(3, turn.Keys[0]);
                Assert.True(turn.TryTake(3));
                Assert.False(turn.TryTake(3));
                Assert.False(turn.TryTake(1, 99));
                Assert.False(turn.TryTake(1, 2));
                Assert.Equal(3, Assert.Single(turn.Taken));
                return turn.TryTake(1, 1);
            })
            : AllocationStrategy<int>.Default.FirstFeasible([[1, 2], [1]], required: true);
        run.SetStrategy(1, strategy);
        run.Replace(1, 0, [1, 2, 3]);
        run.Replace(2, 1, [1, 2]);
        Assert.Equal([(1, 1), (3, 1)], run.Awards());
        run.SetPolicy(1, AllocationPolicy<int>.Default.Prefer([3]).RequireAtLeast(3));
        Assert.Equal([(1, 2), (2, 2)], run.Awards());
        run.SetPolicy(1, AllocationPolicy<int>.Default.Prefer([3]));
        run.SetEligible(1, 1, false);
        Assert.Equal([(1, 2), (2, 2)], run.Awards());
    }

    [Fact]
    public void MissingRequiredChoiceRejectsEvenAtDemandLimit()
    {
        var run = new CapacityAllocation<int, int>();
        run.SetStrategy(1, AllocationStrategy<int>.Default.FirstFeasible([[2]], true));
        run.SetDemand(1, 1, 1);
        run.Replace(1, 0, [1]);
        Assert.Empty(run.Awards());
        run.Replace(1, 0, [1, 2]);
        Assert.Empty(run.Awards());
        run.SetPolicy(1, AllocationPolicy<int>.Default.Prefer([2]));
        Assert.Equal((2, 1), Assert.Single(run.Awards()));
    }

    [Fact]
    public void CustomTurnExpiresAndOnlyConnectedEditsRevisitTheOwner()
    {
        var run = new CapacityAllocation<int, int>();
        AllocationTurn<int>? last = null;
        int calls = 0;
        run.SetStrategy(1, AllocationStrategy<int>.Custom(turn =>
        {
            last = turn;
            calls++;
            Assert.Throws<InvalidOperationException>(() => run.SetCapacity(1, 0));
            Assert.False(turn.TryTake(2));
            Assert.False(turn.TryTake(1, 2));
            return turn.TryTake(1);
        }));
        run.Replace(1, 0, [1]);
        Assert.Throws<InvalidOperationException>(() => last!.TryTake(1));
        run.Replace(2, 1, [2]);
        run.SetCapacity(2, 3);
        run.SetResources(2, [8]);
        Assert.Equal(1, calls);
        run.SetResources(1, [8]);
        run.SetResourceCapacity(8, 1);
        Assert.Equal(3, calls);
        Assert.Equal((1, 1), Assert.Single(run.Awards()));
        run.SetStrategy(1, AllocationStrategy<int>.Custom(t => { t.TryTake(1); return false; }));
        Assert.Equal((2, 2), Assert.Single(run.Awards()));
    }

    [Fact]
    public void ThrowingSelectorClosesTurnAndPoisonsPublication()
    {
        var run = new CapacityAllocation<int, int>();
        AllocationTurn<int>? last = null;
        run.SetStrategy(1, AllocationStrategy<int>.Custom(turn =>
        {
            last = turn;
            turn.TryTake(1);
            throw new FormatException();
        }));
        Assert.Throws<FormatException>(() => run.Replace(1, 0, [1]));
        Assert.Throws<InvalidOperationException>(() => last!.TryTake(1));
        Assert.Throws<InvalidOperationException>(() => run.Awards());
    }
}
