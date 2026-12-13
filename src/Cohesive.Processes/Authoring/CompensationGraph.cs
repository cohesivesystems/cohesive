namespace Cohesive.Processes.Authoring;

// Linked into the analyzer. The planner supplies the actual corrections, while the
// generator uses source steps to count the very same reverse paths for COHPC008.
internal sealed class CompensationGraph<T>(bool cancellable) where T : class
{
    readonly List<T> corrections = new();
    readonly Stack<(string Name, int Start)> nested = new();
    Action? pendingPrefix;

    internal long RequestCount { get; private set; }
    internal bool IsEmpty => corrections.Count == 0;

    internal IReadOnlyList<T> Recover()
    {
        RequestCount += corrections.Count;
        return corrections;
    }

    // The current effect needs a late-receipt correction. The previous effect's
    // ordinary receipt first needs a shared reverse path when a successor appears.
    internal T? BeginEffect()
    {
        if (!cancellable) return null;
        var previous = IsEmpty ? null : corrections[corrections.Count - 1];
        if (pendingPrefix != null)
        {
            pendingPrefix();
            RequestCount++;
        }
        pendingPrefix = null;
        RequestCount++;
        return previous;
    }

    internal void Register(T correction, Action? emitPrefix = null)
    {
        corrections.Add(correction);
        if (cancellable)
            pendingPrefix = emitPrefix ?? CountOnly;
    }

    static void CountOnly() { }

    internal void BeginNested(string name) => nested.Push((name, corrections.Count));

    internal void CompleteNested(string name) => CloseNested(name);

    internal IReadOnlyList<T> CompensateNested(string name)
    {
        int first = CloseNested(name);
        int count = corrections.Count - first;
        var child = corrections.GetRange(first, count);
        corrections.RemoveRange(first, count);
        // The first child effect already materialized its parent's prefix.
        pendingPrefix = null;
        RequestCount += count;
        return child;
    }

    int CloseNested(string name)
    {
        if (nested.Count == 0 || nested.Peek().Name != name)
            throw new InvalidOperationException($"Cannot close inactive compensation scope '{name}'.");
        if (nested.Peek().Start == corrections.Count)
            throw new InvalidOperationException($"Compensation scope '{name}' owns no receipts.");
        return nested.Pop().Start;
    }
}
