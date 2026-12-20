using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Cohesive.Execution;
using Cohesive.Processes.Compilation;

namespace Cohesive.Processes.Execution;

/// <summary>
/// One reducer appends until it publishes its decision. Keep only immutable event data,
/// never the reducer, source map, plan or host. Readers share a single expansion.
/// </summary>
internal sealed class EphemeralProcessTrace(ProcessContinuationIdentity continuation, CompiledProcessPlan plan)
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

    // A short path (e.g. a missing entity) may be observed first. Remember a
    // bounded set of alternatives at each position. A decision records its own
    // selection in two bits, and a published slot is never overwritten.
    const int ChoiceBits = 2;
    const int Variants = 1 << ChoiceBits;
    const int PrefixLimit = sizeof(ulong) * 8 / ChoiceBits;
    internal sealed class Template(Entry metadata)
    {
        internal readonly Entry Metadata = metadata;
    }

    static readonly ConditionalWeakTable<CompiledProcessPlan, Template?[]> prefixes = new();
    Template?[]? prefix = prefixes.GetValue(plan, static _ => new Template?[PrefixLimit * Variants]);
    TokenId prefixToken;
    int prefixLength;
    ulong selections;

    bool TryShare(in Entry entry)
    {
        if (prefixLength == PrefixLimit || entry.Complete is not null
            || entry.Kind is not (ProcessTraceEventKind.NodeEntered or ProcessTraceEventKind.BranchSelected
                or ProcessTraceEventKind.OperationCompleted or ProcessTraceEventKind.TokenAdvanced
                or ProcessTraceEventKind.TerminalReached))
            return false;

        if (prefixLength == 0)
            prefixToken = entry.Token;
        else if (prefixToken != entry.Token)
            return false;

        // The allowed kinds carry only authored IDs, status text and occurrence
        // numbers. Never publish the activation-specific token or a complete event.
        var metadata = entry with { Token = default };
        for (int choice = 0; choice < Variants; choice++)
        {
            ref var slot = ref prefix![prefixLength * Variants + choice];
            var existing = Volatile.Read(ref slot);
            if (existing is null)
                existing = Interlocked.CompareExchange(ref slot, new Template(metadata), null);
            if (existing is not null && existing.Metadata != metadata)
                continue;

            selections |= (ulong)choice << (prefixLength * ChoiceBits);
            prefixLength++;
            return true;
        }
        return false;
    }

    Block? first;
    Block? last;
    ProcessExecutionEvidence? expanded;

    internal int Count { get; private set; }

    internal void Append(Entry entry)
    {
        // Once a path diverges, the entire suffix stays decision-local.
        if (first is null && TryShare(entry))
        {
            Count++;
            return;
        }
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

    internal ProcessTraceView ReadTrace(ProcessExecutionEvidence header)
    {
        // A decision is immutable on publication. Capture the write-once template array
        // before a concurrent full reader releases it. Any local suffix (including
        // protected fields) takes the original, lossless materialization path.
        if (prefixLength == Count && Volatile.Read(ref prefix) is { } templates)
            return new(header, this, templates);
        return new(Materialize(header));
    }

    internal ProcessTraceView.Step ReadStep(ProcessExecutionEvidence header, Template?[] templates, int index)
    {
        int choice = (int)((selections >> (index * ChoiceBits)) & (Variants - 1));
        return new(header, continuation, prefixToken, index, templates[index * Variants + choice]!);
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
            for (var i = 0; i < prefixLength; i++)
                trace.Add(ReadStep(header, prefix!, i).ToEvent());
            for (var block = first; block is not null; block = block.Next)
            {
                for (var i = 0; i < block.Used; i++)
                    block.Items[i].Expand(trace, header, continuation);
            }
            var result = header with { Trace = trace.MoveToImmutable() };
            Volatile.Write(ref expanded, result);
            Volatile.Write(ref prefix, null);
            first = last = null;
            return result;
        }
    }
}
