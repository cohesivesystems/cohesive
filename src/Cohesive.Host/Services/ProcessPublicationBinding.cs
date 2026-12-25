using Cohesive.Api.Execution.Services;
using Cohesive.Execution;
using Cohesive.Integrations;

namespace Cohesive.Host.Services;

/// <summary>Connect prepared source commands to ingestion without a second invocation path.</summary>
public static class ProcessPublicationBinding
{
    /// <summary>Classify all command outcomes once. Strict transition refusal always stops the page.</summary>
    /// <exception cref="ArgumentException">An outcome is missing, unknown, aliased or classified twice.</exception>
    public static IProcessPublication<TRecord> AsPublication<TRecord, TResult>(this SourceCommand<TRecord, TResult> command,
        TResult[] accept, TResult[] reject) where TResult : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(accept);
        ArgumentNullException.ThrowIfNull(reject);
        var outcomes = Enum.GetValues<TResult>();
        var declared = accept.Concat(reject).ToHashSet();
        if (accept.Length == 0 || accept.Length + reject.Length != outcomes.Length
            || declared.Count != outcomes.Length || !declared.SetEquals(outcomes))
            throw new ArgumentException("Classify every distinct Process outcome exactly once and accept at least one.");
        var target = new ProcessPublicationTarget(command.Document.Reference,
            [.. accept.Select(v => v.ToString()).Order(StringComparer.Ordinal)],
            [.. reject.Select(v => v.ToString()).Order(StringComparer.Ordinal)]);
        return new Publication<TRecord, TResult>(command, target);
    }

    sealed class Publication<TRecord, TResult>(SourceCommand<TRecord, TResult> command, ProcessPublicationTarget target)
        : IProcessPublication<TRecord> where TResult : struct, Enum
    {
        public ExecutionDefinitionDocument Document => command.Document;
        public InteractionAuthorityScope Scope => command.Scope;
        public ProcessPublicationTarget Target => target;

        public async ValueTask<PublicationDecision> PublishAsync(string source, TRecord record, CancellationToken cancellationToken)
        {
            var result = await command.ExecuteAsync(source, record, cancellationToken).ConfigureAwait(false);
            if (result.IsTransitionRejected) return PublicationDecision.TransitionRejected;
            var outcome = result.RequireResult().ToString();
            if (target.Accepted.Contains(outcome, StringComparer.Ordinal)) return PublicationDecision.Accepted;
            if (target.Rejected.Contains(outcome, StringComparer.Ordinal)) return PublicationDecision.Rejected;
            throw new InvalidOperationException("The Process returned an undeclared outcome.");
        }
    }
}
