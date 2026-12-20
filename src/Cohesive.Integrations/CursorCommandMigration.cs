using Cohesive.Execution;

namespace Cohesive.Integrations;

/// <summary>Authorize one change to a feed's destination Process. The previous reference must include
/// its original fingerprint. The destination supplies the exact new definition at binding time.</summary>
public sealed record CursorCommandMigration(ExecutionDefinitionReference Previous, ExecutionRevisionId ToRevision)
{
    internal void Validate(IngestionDefinition definition)
    {
        var target = definition.PublicationTarget?.Process;
        if (Previous is null || target is null || target.DefinitionId != Previous.DefinitionId ||
            target.RevisionId != ToRevision || target.RevisionId == Previous.RevisionId)
            throw new ArgumentException("Expected a different revision of the same bound publication Process.");
    }
}

/// <summary>Evidence retained on a checkpoint-only entry. Reconstruct both definition references
/// from a single protocol by substituting only its destination command.</summary>
public sealed record IngestionCommandChange(ExecutionDefinitionReference PreviousCommand, IngestionDefinition Successor)
{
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
        return Reference(Successor with { PublicationTarget = target with { Process = PreviousCommand } });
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
