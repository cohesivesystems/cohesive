namespace Cohesive.Processes.Authoring;

// Linked into the analyzer. The planner supplies the actual corrections, while the
// generator uses source steps to count the very same reverse paths for COHPC008.
internal sealed class CompensationGraph<T>(bool cancellable) where T : class
{
    readonly List<T> corrections = new();
    readonly Stack<(string Name, int Start, int Width)> nested = new();
    Action? pendingPrefix;
    int width;

    internal long RequestCount { get; private set; }
    internal string? NestedScope => nested.Count == 0 ? null : nested.Peek().Name;
    internal bool IsEmpty => corrections.Count == 0;

    internal IReadOnlyList<T> Recover()
    {
        RequestCount += width;
        return corrections;
    }

    // The current effect needs a late-receipt correction. The previous effect's
    // ordinary receipt first needs a shared reverse path when a successor appears.
    internal T? BeginEffect() => BeginParallel(1);

    internal T? BeginParallel(int branches)
    {
        if (!cancellable) return null;
        var previous = IsEmpty ? null : corrections[corrections.Count - 1];
        if (pendingPrefix != null)
        {
            pendingPrefix();
            RequestCount++;
        }
        pendingPrefix = null;
        RequestCount += branches;
        return previous;
    }

    internal void Register(T correction, Action? emitPrefix = null)
    {
        width++;
        corrections.Add(correction);
        if (cancellable)
            pendingPrefix = emitPrefix ?? CountOnly;
    }

    static void CountOnly() { }

    // A partial group may need one conditional correction per member. A fully
    // committed group owns that same width on each later recovery path.
    internal void RegisterParallel(T group, int branches)
    {
        RequestCount += branches;
        width += branches;
        corrections.Add(group);
    }

    internal void BeginNested(string name) => nested.Push((name, corrections.Count, width));

    internal void CompleteNested(string name) => CloseNested(name);

    internal IReadOnlyList<T> CompensateNested(string name)
    {
        var (first, priorWidth) = CloseNested(name);
        int count = corrections.Count - first;
        var child = corrections.GetRange(first, count);
        corrections.RemoveRange(first, count);
        // The first child effect already materialized its parent's prefix.
        pendingPrefix = null;
        RequestCount += width - priorWidth;
        width = priorWidth;
        return child;
    }

    (int Start, int Width) CloseNested(string name)
    {
        if (nested.Count == 0 || nested.Peek().Name != name)
            throw new InvalidOperationException($"Cannot close inactive compensation scope '{name}'.");
        if (nested.Peek().Start == corrections.Count)
            throw new InvalidOperationException($"Compensation scope '{name}' owns no receipts.");
        var closed = nested.Pop();
        return (closed.Start, closed.Width);
    }
}
