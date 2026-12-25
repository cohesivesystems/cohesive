using Cohesive.Execution;
using Cohesive.Identity;
using Cohesive.Prelude;
using Cohesive.Storage;

namespace Cohesive.Api.Execution.Services;

/// <summary>A prepared command for trusted non-HTTP invocations, including jobs and message consumers.</summary>
/// <typeparam name="TRecord">Source payload, never the authority for the actor.</typeparam>
/// <typeparam name="TResult">Original typed Process outcome.</typeparam>
public sealed class SourceCommand<TRecord, TResult>
{
    readonly Func<string, TRecord, CancellationToken, ValueTask<AtomicProcessExecution<TResult>>> invoke;

    internal SourceCommand(ExecutionDefinitionDocument document, InteractionAuthorityScope scope,
        Func<string, TRecord, CancellationToken, ValueTask<AtomicProcessExecution<TResult>>> invoke)
        => (Document, Scope, this.invoke) = (document, scope, invoke);

    /// <summary>Exact command definition for dependency inspection.</summary>
    public ExecutionDefinitionDocument Document { get; }
    /// <summary>Authority and physical partition of the prepared executor.</summary>
    public InteractionAuthorityScope Scope { get; }

    /// <summary>Invoke with a trusted actor supplied by the host, independently of the payload.</summary>
    /// <remarks>The actor identifies the source for auditing. Only the executing principal supplies grants.</remarks>
    public ValueTask<AtomicProcessExecution<TResult>> ExecuteAsync(string actor, TRecord record,
        CancellationToken cancellationToken = default) => invoke(actor, record, cancellationToken);
}

/// <summary>Background execution policy for prepared atomic commands.</summary>
public static class SourceCommandBinding
{
    extension<TInput, TResult>(IPreparedAtomicProcess<TInput, TResult> command)
    {
        /// <summary>Bind an execution identity, an explicit grant, trusted attribution and input mapping.</summary>
        /// <typeparam name="TRecord">Payload sent by the source.</typeparam>
        /// <param name="executeAs">Trusted host identity. Its grant expiry is checked on every call.</param>
        /// <param name="scopeKind">Required single effective scope kind.</param>
        /// <param name="capability">Required grant in the command's partition.</param>
        /// <param name="auditSource">Trusted channel name.</param>
        /// <param name="operation">Public operation label selected by the application.</param>
        /// <param name="input">Map the trusted actor and payload to the command input.</param>
        /// <param name="contexts">Optional host clock and trace defaults.</param>
        public SourceCommand<TRecord, TResult> BindSource<TRecord>(IdentityContext executeAs,
            string scopeKind, string capability, string auditSource, Func<TRecord, string> operation,
            Func<string, TRecord, TInput> input, IOperationContextFactory? contexts = null)
        {
            ArgumentNullException.ThrowIfNull(command);
            ArgumentNullException.ThrowIfNull(executeAs);
            ArgumentException.ThrowIfNullOrWhiteSpace(scopeKind);
            ArgumentException.ThrowIfNullOrWhiteSpace(capability);
            ArgumentException.ThrowIfNullOrWhiteSpace(auditSource);
            ArgumentNullException.ThrowIfNull(operation);
            ArgumentNullException.ThrowIfNull(input);
            var partition = command.Scope.Tenant;
            if (partition is null || !executeAs.TryGetSingleEffectiveScope(scopeKind, out var selected) ||
                selected?.ResolvePartitionKey() != partition)
                throw new ArgumentException("The worker must select the prepared command's partition.", nameof(executeAs));

            async ValueTask<AtomicProcessExecution<TResult>> Invoke(string actor, TRecord record, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                ArgumentException.ThrowIfNullOrWhiteSpace(actor);
                var context = (contexts?.Create(cancellationToken: ct) ?? OperationContext.Create(cancellationToken: ct))
                    .WithIdentityContext(executeAs);
                var grant = await IdentityServiceInvocationAuthorization.ResolveGrantsAsync(
                    context, scopeKind, [capability], directory: null).ConfigureAwait(false);
                if (grant.Scope?.ResolvePartitionKey() != partition)
                    throw new UnauthorizedAccessException("The worker lacks the command grant in this partition.");
                context = context.WithAuditAttribution(new(actor, auditSource, operation(record), Guid.NewGuid()));
                return await command.ExecuteAsync(context, input(actor, record)).ConfigureAwait(false);
            }
            return new(command.Document, command.Scope, Invoke);
        }
    }
}
