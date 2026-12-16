using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Cohesive.Execution;

namespace Cohesive.Processes.Execution;

/// <summary>
/// One reducer appends until it publishes its decision. Keep only immutable event data,
/// never the reducer, source map, plan or host. Readers share a single expansion.
/// </summary>
internal sealed class EphemeralProcessTrace(ProcessContinuationIdentity continuation)
{
    // Each entry's position is its sequence. Definition and activation are in the header.
    // Uncommon events carry the complete original record including protected evidence.
    internal readonly record struct Entry(
        ProcessTraceEventKind Kind,
        TokenId Token,
        ExecutionNodeId Node,
        ExecutionNodeId? BranchOrClause,
        string? Detail,
        ImmutableArray<string> SourceReferences,
        long? OperationOccurrence,
        ProcessTraceEvent? Complete = null);

    // Grow by small blocks. Geometric array growth would copy the much larger value entries.
    const int BlockSize = 4;
    [InlineArray(BlockSize)]
    struct Entries
    {
        Entry first;
    }

    sealed class Block
    {
        internal Entries Items;
        internal Block? Next;
    }

    Block? first;
    Block? last;
    ProcessExecutionEvidence? expanded;

    internal int Count { get; private set; }

    internal void Append(Entry entry)
    {
        var offset = Count % BlockSize;
        if (offset == 0)
        {
            var block = new Block();
            if (last is null) first = block;
            else last.Next = block;
            last = block;
        }
        last!.Items[offset] = entry;
        Count++;
    }

    internal ProcessExecutionEvidence Materialize(ProcessExecutionEvidence header)
    {
        if (Volatile.Read(ref expanded) is { } ready)
            return ready;
        lock (this)
        {
            if (expanded is not null)
                return expanded;
            var trace = ImmutableArray.CreateBuilder<ProcessTraceEvent>(Count);
            for (var block = first; block is not null; block = block.Next)
            {
                var length = Math.Min(BlockSize, Count - trace.Count);
                for (var i = 0; i < length; i++)
                {
                    ref readonly var entry = ref block.Items[i];
                    trace.Add(entry.Complete ?? new ProcessTraceEvent(
                        trace.Count, entry.Kind, header.Definition, continuation, header.Activation,
                        entry.Token, entry.Node, entry.BranchOrClause, null, entry.Detail,
                        entry.SourceReferences, OperationOccurrence: entry.OperationOccurrence));
                }
            }
            var result = header with { Trace = trace.MoveToImmutable() };
            Volatile.Write(ref expanded, result);
            first = last = null;
            return result;
        }
    }
}
