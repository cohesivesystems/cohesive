using Cohesive.Execution;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.IR;

namespace Cohesive.Processes.Execution;

/// <summary>Target preparation for one exact Process with an atomic root.</summary>
/// <remarks>The provider must prove participation of every data operation and the declared isolation
/// before supplying this binding. Opening the scope is deferred until the input is admitted.</remarks>
public interface IAtomicProcessBinding
{
    /// <summary>Plan compiled with the provider's exact operation links.</summary>
    CompiledProcessPlan Plan { get; }

    /// <summary>Authority and tenant boundary for every participating operation.</summary>
    InteractionAuthorityScope Scope { get; }

    /// <summary>Exact isolation semantics supplied by this binding.</summary>
    ProcessIsolation Isolation { get; }

    /// <summary>Target evidence for this realization, including its transaction boundary.</summary>
    ProcessInterpreterCapabilityProfile Capabilities { get; }

    /// <summary>Open a fresh isolated host for the admitted authority. Never reuse a transaction across attempts.</summary>
    ValueTask<IAtomicProcessSession> BeginAsync(OperationContext context, ProcessActivationContext activation);

    /// <summary>Open an attempt with its admitted input for providers that can prepare independent
    /// operations from immutable input fields. Ordinary bindings need only implement the two-argument overload.</summary>
    ValueTask<IAtomicProcessSession> BeginAsync(OperationContext context, ProcessActivationContext activation,
        PortableValue input) => BeginAsync(context, activation);
}

/// <summary>One transaction-bound set of physical operations. Disposing without commit aborts the transaction.</summary>
public interface IAtomicProcessSession : IAsyncProcessReferenceHost, IAsyncDisposable
{
    /// <summary>Publish all provisional effects. A lost acknowledgement does not prove rollback.</summary>
    ValueTask CommitAsync(CancellationToken cancellationToken);
}

/// <summary>A session that can stage one locked write while the reducer selects the next operation.</summary>
/// <remarks>The provider must flush before any dependent operation. If the command fails,
/// the staged node remains the first unconfirmed operation until the session is disposed.</remarks>
public interface IStagedAtomicProcessSession : IAtomicProcessSession
{
    /// <summary>First provisional operation whose physical command is still outstanding.</summary>
    ExecutionNodeId? UnconfirmedWrite { get; }

    /// <summary>Confirm the last write before publishing a terminal decision.</summary>
    ValueTask FlushAsync(OperationContext context);
}
