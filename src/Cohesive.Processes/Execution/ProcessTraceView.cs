using System.Collections.Immutable;
using Cohesive.Execution;

namespace Cohesive.Processes.Execution;

/// <summary>Ordered, read-only access to the events of one activation.</summary>
/// <remarks>A view captures the chosen trace representation. Reading common fields of a compact
/// trace does not allocate event records. Use <see cref="Step.ToEvent"/> for the complete event,
/// including interaction or receipt evidence, or the decision's Evidence for the full array.</remarks>
public readonly struct ProcessTraceView
{
    readonly ProcessExecutionEvidence header;
    readonly EphemeralProcessTrace? compact;
    readonly EphemeralProcessTrace.Template?[]? templates;

    internal ProcessTraceView(ProcessExecutionEvidence evidence) => header = evidence;

    internal ProcessTraceView(ProcessExecutionEvidence header, EphemeralProcessTrace compact,
        EphemeralProcessTrace.Template?[] templates)
    {
        this.header = header;
        this.compact = compact;
        this.templates = templates;
    }

    /// <summary>Process definition recorded for this activation.</summary>
    public ExecutionDefinitionReference Definition => header.Definition;

    /// <summary>Activation identity recorded by the interpreter.</summary>
    public ActivationId Activation => header.Activation;

    /// <summary>Number of recorded events, including individual entries and advances.</summary>
    public int Count => compact?.Count ?? header?.Trace.Length ?? 0;

    /// <summary>Reads a step by zero-based position, preserving its recorded sequence.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The position is outside this trace.</exception>
    public Step this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count)
                throw new ArgumentOutOfRangeException(nameof(index));
            return compact is null ? new(header.Trace[index]) : compact.ReadStep(header, templates!, index);
        }
    }

    /// <summary>Common event fields backed by immutable metadata or a complete event.</summary>
    public readonly struct Step
    {
        readonly ProcessTraceEvent? complete;
        readonly EphemeralProcessTrace.Template? template;

        internal Step(ProcessTraceEvent item)
        {
            complete = item;
            Sequence = item.Sequence;
            Definition = item.Definition;
            Continuation = item.Continuation;
            Activation = item.Activation;
            Token = item.Token;
        }

        internal Step(ProcessExecutionEvidence header, ProcessContinuationIdentity continuation,
            TokenId token, int sequence, EphemeralProcessTrace.Template template)
        {
            this.template = template;
            Sequence = sequence;
            Definition = header.Definition;
            Continuation = continuation;
            Activation = header.Activation;
            Token = token;
        }

        /// <inheritdoc cref="ProcessTraceEvent.Sequence"/>
        public int Sequence { get; }
        /// <inheritdoc cref="ProcessTraceEvent.Definition"/>
        public ExecutionDefinitionReference Definition { get; }
        /// <inheritdoc cref="ProcessTraceEvent.Continuation"/>
        public ProcessContinuationIdentity Continuation { get; }
        /// <inheritdoc cref="ProcessTraceEvent.Activation"/>
        public ActivationId Activation { get; }
        /// <inheritdoc cref="ProcessTraceEvent.Token"/>
        public TokenId Token { get; }
        /// <inheritdoc cref="ProcessTraceEvent.Kind"/>
        public ProcessTraceEventKind Kind => complete is null ? template!.Metadata.Kind : complete.Kind;
        /// <inheritdoc cref="ProcessTraceEvent.Node"/>
        public ExecutionNodeId Node => complete is null ? template!.Metadata.Node : complete.Node;
        /// <inheritdoc cref="ProcessTraceEvent.BranchOrClause"/>
        public ExecutionNodeId? BranchOrClause => complete is null ? template!.Metadata.BranchOrClause : complete.BranchOrClause;
        /// <inheritdoc cref="ProcessTraceEvent.Detail"/>
        public string? Detail => complete is null ? template!.Metadata.Detail : complete.Detail;
        /// <inheritdoc cref="ProcessTraceEvent.SourceReferences"/>
        public ImmutableArray<string> SourceReferences => complete is null ? template!.Metadata.SourceReferences : complete.SourceReferences;
        /// <inheritdoc cref="ProcessTraceEvent.OperationOccurrence"/>
        public long? OperationOccurrence => complete is null ? template!.Metadata.OperationOccurrence : complete.OperationOccurrence;

        /// <summary>Returns the original rich event or expands just this compact step.</summary>
        public ProcessTraceEvent ToEvent() => complete ?? new(Sequence, Kind, Definition, Continuation,
            Activation, Token, Node, BranchOrClause, null, Detail, SourceReferences, OperationOccurrence: OperationOccurrence);
    }
}
