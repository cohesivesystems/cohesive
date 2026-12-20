using System.Collections.Immutable;
using Cohesive.Execution;

namespace Cohesive.Integrations;

/// <summary>Logical publication decision table and exact downstream Process dependency.</summary>
/// <param name="Process">Definition, revision and fingerprint of the invoked Process.</param>
/// <param name="Accepted">Successful terminal outcomes in ordinal name order, including confirmed replays.</param>
/// <param name="Rejected">Terminal outcomes that stop publication without advancing progress.</param>
public sealed record ProcessPublicationTarget(ExecutionDefinitionReference Process,
    ImmutableArray<string> Accepted, ImmutableArray<string> Rejected)
{
    internal bool IsValid()
    {
        static bool Sorted(ImmutableArray<string> names) => !names.IsDefault && !names.Any(string.IsNullOrWhiteSpace)
            && names.SequenceEqual(names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        return Process is not null && !Accepted.IsDefaultOrEmpty && Sorted(Accepted) && Sorted(Rejected)
            && !Accepted.Intersect(Rejected, StringComparer.Ordinal).Any();
    }
}

/// <summary>Publication decisions. Transport, authorization and execution errors propagate separately.</summary>
public enum PublicationDecision
{
    /// <summary>The declared command returned a negative result.</summary>
    Rejected,
    /// <summary>The command committed a positive result or confirmed an earlier acceptance.</summary>
    Accepted,
    /// <summary>A strict transition rejected its input and rolled back the transaction.</summary>
    TransitionRejected
}

/// <summary>Host implementation of a publication request bound to one exact command document.</summary>
/// <typeparam name="TRecord">Untrusted source record.</typeparam>
public interface IProcessPublication<in TRecord>
{
    /// <summary>Exact dependency included in the ingestion compilation.</summary>
    ExecutionDefinitionDocument Document { get; }
    /// <summary>Bound destination authority and partition.</summary>
    InteractionAuthorityScope Scope { get; }
    /// <summary>Portable command identity and outcome mapping.</summary>
    ProcessPublicationTarget Target { get; }
    /// <summary>Invoke one command with the trusted source from the ledger address.</summary>
    ValueTask<PublicationDecision> PublishAsync(string source, TRecord record, CancellationToken cancellationToken);
}

/// <summary>The publication failure branch stopped a page. Earlier records may have committed.</summary>
public sealed class IngestionRejectedException : Exception
{
    internal IngestionRejectedException(PublicationDecision decision)
        : base($"Publication was refused ({decision}). The page checkpoint was not advanced.") => Decision = decision;

    /// <summary>Declared result refusal or strict transition rejection.</summary>
    public PublicationDecision Decision { get; }
}
