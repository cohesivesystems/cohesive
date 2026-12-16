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

    // A node often records entry, one operation or branch, then advancement.
    // Store the two surrounding events only when actually appended. The middle
    // event remains independent, including when either neighbor is absent.
    struct Slot(Entry item)
    {
        readonly ProcessTraceEventKind kind = item.Kind;
        readonly TokenId token = item.Token;
        readonly ExecutionNodeId node = item.Node;
        readonly ImmutableArray<string> sources = item.SourceReferences;
        readonly string? detail = item.Detail;
        readonly ProcessTraceEvent? complete = item.Complete;

        // Keep presence separate from the value. Zero occurrences and even a
        // present default branch must round-trip without a sentinel.
        readonly bool hasBranch = item.BranchOrClause.HasValue;
        readonly ExecutionNodeId branch = item.BranchOrClause.GetValueOrDefault();
        readonly bool hasOccurrence = item.OperationOccurrence.HasValue;
        readonly long occurrence = item.OperationOccurrence.GetValueOrDefault();

        bool entered;
        string? advance;

        internal bool TryExtend(in Entry next)
        {
            if (advance is not null || complete is not null || next.Complete is not null
                || token != next.Token || node != next.Node || sources != next.SourceReferences)
                return false;

            if (next.Kind == ProcessTraceEventKind.TokenAdvanced && next.Detail is not null
                && next.BranchOrClause is null && next.OperationOccurrence is null)
            {
                advance = next.Detail;
                return true;
            }

            if (entered || kind != ProcessTraceEventKind.NodeEntered || detail is not null
                || hasBranch || hasOccurrence)
                return false;

            this = new Slot(next) { entered = true };
            return true;
        }

        internal readonly void Expand(ImmutableArray<ProcessTraceEvent>.Builder trace,
            ProcessExecutionEvidence header, ProcessContinuationIdentity continuation)
        {
            if (entered)
                trace.Add(new(trace.Count, ProcessTraceEventKind.NodeEntered, header.Definition, continuation,
                    header.Activation, token, node, null, null, null, sources));
            trace.Add(complete ?? new ProcessTraceEvent(trace.Count, kind, header.Definition, continuation,
                header.Activation, token, node, hasBranch ? branch : null, null, detail, sources,
                OperationOccurrence: hasOccurrence ? occurrence : null));
            if (advance is not null)
                trace.Add(new(trace.Count, ProcessTraceEventKind.TokenAdvanced, header.Definition, continuation,
                    header.Activation, token, node, null, null, advance, sources));
        }
    }

    const int BlockSize = 4;
    [InlineArray(BlockSize)]
    struct Slots
    {
        Slot first;
    }

    sealed class Block
    {
        internal Slots Items;
        internal int Used;
        internal Block? Next;
    }

    Block? first;
    Block? last;
    ProcessExecutionEvidence? expanded;

    internal int Count { get; private set; }

    internal void Append(Entry entry)
    {
        if (last is null || !last.Items[last.Used - 1].TryExtend(entry))
        {
            if (last is null || last.Used == BlockSize)
            {
                var block = new Block();
                if (last is null) first = block;
                else last.Next = block;
                last = block;
            }
            last.Items[last.Used++] = new Slot(entry);
        }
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
                for (var i = 0; i < block.Used; i++)
                    block.Items[i].Expand(trace, header, continuation);
            }
            var result = header with { Trace = trace.MoveToImmutable() };
            Volatile.Write(ref expanded, result);
            first = last = null;
            return result;
        }
    }
}
