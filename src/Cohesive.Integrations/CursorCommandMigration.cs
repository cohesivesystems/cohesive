using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Cohesive.Execution;

namespace Cohesive.Integrations;

/// <summary>Authorize one change to a feed's destination Process. The previous reference must include
/// its original fingerprint. The destination supplies the exact new definition at binding time.</summary>
public sealed record CursorCommandMigration(ExecutionDefinitionReference Previous, ExecutionRevisionId ToRevision)
{
    /// <summary>Optional pinned changes to the page accepted at the same cursor. Match by both
    /// successor contracts so a registration can cover independent live and backfill flows.</summary>
    public ImmutableArray<CursorPageUpgrade> Pages { get; init; } = [];

    internal CursorPageUpgrade? Page(IngestionDefinition definition) => Pages.SingleOrDefault(p =>
        p.NextAcquire == definition.Acquire.Definition.Fingerprint && p.NextPublish == definition.Publish.Definition.Fingerprint);

    internal void Validate(IngestionDefinition definition)
    {
        if (Pages.IsDefault || Pages.Any(p => p is null || !p.Complete) ||
            Pages.DistinctBy(p => (p.NextAcquire, p.NextPublish)).Count() != Pages.Length)
            throw new ArgumentException("Name one complete contract migration per successor page.");
        var target = definition.PublicationTarget?.Process;
        if (Previous is null || target is null || target.DefinitionId != Previous.DefinitionId ||
            target.RevisionId != ToRevision || target.RevisionId == Previous.RevisionId)
            throw new ArgumentException("Expected a different revision of the same bound publication Process.");
    }
}

/// <summary>Explicit assertion of page compatibility by the operator. Only the two contract
/// fingerprints can change. Request names, revisions, completion and cursor protocol stay fixed.</summary>
public sealed record CursorPageUpgrade(ExecutionDefinitionFingerprint PreviousAcquire,
    ExecutionDefinitionFingerprint PreviousPublish, ExecutionDefinitionFingerprint NextAcquire,
    ExecutionDefinitionFingerprint NextPublish)
{
    internal bool Complete => PreviousAcquire is not null && PreviousPublish is not null
        && NextAcquire is not null && NextPublish is not null;

    /// <summary>Extract the two pinned page contracts from compiled ingestion definitions.</summary>
    public static CursorPageUpgrade Between(IngestionDefinition previous, IngestionDefinition next)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(next);
        return new(previous.Acquire.Definition.Fingerprint, previous.Publish.Definition.Fingerprint,
            next.Acquire.Definition.Fingerprint, next.Publish.Definition.Fingerprint);
    }
}

/// <summary>Evidence retained on a checkpoint-only entry. Reconstruct both definition references
/// from a single protocol by substituting the command and any explicitly approved page fingerprints.</summary>
public sealed record IngestionCommandChange(ExecutionDefinitionReference PreviousCommand, IngestionDefinition Successor)
{
    /// <summary>Only the selected page migration is included in the receipt.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CursorPageUpgrade? Page { get; init; }

    internal ExecutionDefinitionReference Verify(ExecutionDefinitionReference definition, ExecutionProvenance origin)
    {
        ArgumentNullException.ThrowIfNull(Successor);
        if (Successor.PublicationTarget is not { } target || !target.IsValid() || Successor.AdvanceLedger is null)
            throw new ArgumentException("A migration requires a typed publication and separate ledger.");
        new CursorCommandMigration(PreviousCommand, target.Process.RevisionId).Validate(Successor);
        ExecutionDefinitionReference Reference(IngestionDefinition protocol) =>
            IngestionDefinitionDocuments.Create(definition.DefinitionId, definition.RevisionId, protocol, origin).Reference;
        if (Reference(Successor) != definition)
            throw new ArgumentException("Migration does not match its successor.");
        var previous = Successor with { PublicationTarget = target with { Process = PreviousCommand } };
        if (Page is not null)
        {
            if (!Page.Complete || Page.NextAcquire != Successor.Acquire.Definition.Fingerprint ||
                Page.NextPublish != Successor.Publish.Definition.Fingerprint)
                throw new ArgumentException("Unexpected successor page contracts.");
            previous = previous with
            {
                Acquire = Pin(previous.Acquire.Definition, Page.PreviousAcquire),
                Publish = Pin(previous.Publish.Definition, Page.PreviousPublish)
            };
        }
        return Reference(previous);

        static RequestContractReference Pin(ExecutionDefinitionReference request, ExecutionDefinitionFingerprint fingerprint) =>
            new(new(request.DefinitionId, request.RevisionId, fingerprint));
    }

    internal IngestionPublicationReceipt Marker(long revision, ExecutionDefinitionReference next) =>
        new(FormattableString.Invariant($"checkpoint-migration/{revision}"), next.Fingerprint.Value,
            PreviousCommand.Fingerprint.Value);

    internal ExecutionDefinitionDocument Prepare(IngestionLedgerEntry current, ExecutionDefinitionReference next,
        ExecutionProvenance origin)
    {
        if (Verify(next, origin) != current.Definition)
            throw new InvalidOperationException("Checkpoint does not match the declared predecessor and cursor protocol.");
        return IngestionLedgerDocuments.Create(new(current.Address, next, current.Revision, current.Position,
            Marker(current.Revision, next)) { Isolation = current.Isolation, Migration = this }, origin);
    }
}
