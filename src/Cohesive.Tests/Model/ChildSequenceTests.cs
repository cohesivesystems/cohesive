using Cohesive.Model;

namespace Cohesive.Tests.Model;

public sealed class ChildSequenceTests
{
    [Fact]
    public void SplitMergeAndDemotionPreservePositionsAndInsertionPoints()
    {
        var random = new Random(123);
        var rows = new List<int>();
        var snapshot = new ChildSequence<int>([]);
        var forks = new List<(ChildSequence<int> Items, int[] Expected)>();

        // Grow through promotion, move keys between arbitrary blocks, then
        // remove back through demotion. Save forks before any flat reads.
        for (int step = 0; step < 1500; step++)
        {
            int? from = step < 300 ? null : random.Next(rows.Count);
            if (from.HasValue) rows.RemoveAt(from.Value);
            int value = (step * 997 % 2003) * 2;
            int? to = null;
            if (step < 1200)
            {
                to = ~rows.BinarySearch(value);
                rows.Insert(to.Value, value);
            }
            snapshot = snapshot.Splice(from, to, value);
            Assert.Equal(rows.Count, snapshot.Length);
            if (step % 13 == 0) forks.Add((snapshot, rows.ToArray()));
            if (rows.Count == 0) continue;
            int position = random.Next(rows.Count);
            var key = rows[position];
            Assert.Equal(key, snapshot[position]);
            Assert.Equal(position, snapshot.Search(key, Comparer<int>.Default));
            Assert.Equal(~position, snapshot.Search(key - 1, Comparer<int>.Default));
            Assert.Equal(~rows.Count, snapshot.Search(int.MaxValue, Comparer<int>.Default));
        }
        foreach (var (items, expected) in forks)
            Assert.Equal(expected, items.Array);
    }
}
