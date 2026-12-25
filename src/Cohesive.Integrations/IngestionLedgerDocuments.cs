using Cohesive.Model;
using Cohesive.Execution;
using Cohesive.Model.Serialization;

namespace Cohesive.Integrations;

/// <summary>Canonical durable advancement intents sharing the execution document wire, fingerprints and provenance.</summary>
public static class IngestionLedgerDocuments
{
    static readonly ExecutionDefinitionDocumentProjection<IngestionLedgerAdvance> Projection = new(
        new("integration.ingestion.ledger-advance.v1"), "integrations.ledger.kind", "integrations.ledger.projection",
        "integrations.ledger.wire", "Ledger advancement must use the canonical wire representation.");

    /// <summary>Creates a validated immutable advancement proposal for persistence before ledger dispatch.</summary>
    /// <param name="advance">Exact scope, revision, progress and confirmed sink evidence.</param>
    /// <param name="provenance">Producer attribution, retained in the shared envelope.</param>
    /// <returns>A canonical fingerprinted document; persistence is the caller's responsibility.</returns>
    /// <exception cref="ArgumentException">An advancement field or provenance is invalid.</exception>
    /// <exception cref="ArgumentNullException">Advancement or provenance is null.</exception>
    public static ExecutionDefinitionDocument Create(IngestionLedgerAdvance advance, ExecutionProvenance provenance)
    {
        ArgumentNullException.ThrowIfNull(advance);
        var validation = Validate(advance, provenance);
        if (!validation.IsValid) throw new ArgumentException("Invalid ledger advancement: " + validation.Diagnostics[0].Code, nameof(advance));
        return ExecutionDefinitionDocument.Create(Projection.Kind,
            ScopeId(advance.Address),
            new(advance.Publication.PublicationId), advance, provenance);
    }

    /// <summary>Stable storage identity of a validated ledger address, independent of progress and revision.</summary>
    public static ExecutionDefinitionId ScopeId(IngestionLedgerAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        address.Validate();
        return new("ingestion-ledger/" + Uri.EscapeDataString(address.Flow) + "/"
            + Uri.EscapeDataString(address.Source) + "/" + Uri.EscapeDataString(address.Destination)
            + "/" + Uri.EscapeDataString(address.Partition));
    }

    /// <summary>Reopen exact evidence from an adapter's committed log. Never use an uncommitted proposal.</summary>
    public static IngestionLedgerReceipt ReadCommittedReceipt(string json)
    {
        var result = TryDeserialize(json, out var document, out var advance);
        if (!result.IsValid)
            throw new InvalidDataException("Invalid stored advancement: " + result.Diagnostics[0].Code);
        return Receipt(document!.Reference, advance!);
    }

    internal static IngestionLedgerReceipt Receipt(ExecutionDefinitionReference reference, IngestionLedgerAdvance advance) =>
        new(reference, new(advance.Address, advance.Definition, advance.ExpectedRevision + 1, advance.Position) { Isolation = advance.Isolation });

    /// <summary>Reopens the strict shared document envelope and validates its ledger projection.</summary>
    /// <param name="json">Persisted advancement document JSON.</param>
    /// <param name="document">Receives the parsed shared document when available.</param>
    /// <param name="advance">Receives the validated advancement only on success.</param>
    /// <returns>Structured integrity, version, wire and invariant diagnostics.</returns>
    public static DocumentValidationResult TryDeserialize(string json, out ExecutionDefinitionDocument? document,
        out IngestionLedgerAdvance? advance)
    {
        var result = ExecutionDefinitionJsonSerializer.TryDeserialize(json, out document);
        if (!result.IsValid) { advance = null; return result; }
        return TryRead(document!, out advance);
    }

    /// <summary>Validates an immutable advancement without I/O.</summary>
    /// <param name="document">Exact advancement document.</param>
    /// <param name="advance">Receives a valid projection only on success.</param>
    /// <returns>Structured diagnostics, including unsupported extensions.</returns>
    /// <exception cref="ArgumentNullException">Document is null.</exception>
    public static DocumentValidationResult TryRead(ExecutionDefinitionDocument document, out IngestionLedgerAdvance? advance)
    {
        ArgumentNullException.ThrowIfNull(document);
        advance = null;
        if (!document.Extensions.IsDefaultOrEmpty) return Error("extension", "Ledger extensions require explicit interpretation.");
        var result = Projection.ValidateAndProject(ExecutionDefinitionDocumentValidator.Validate(document), document, item => Validate(item, document.Metadata.Provenance), out advance);
        if (!result.IsValid) return result;
        if (document.Reference.DefinitionId == ScopeId(advance!.Address)
            && document.Reference.RevisionId.Value == advance.Publication.PublicationId) return result;
        advance = null;
        return Error("identity", "Ledger document identity must match its address and publication.");
    }

    internal static IngestionLedgerAdvance Read(ExecutionDefinitionDocument document)
    {
        var result = TryRead(document, out var advance);
        if (!result.IsValid) throw new ArgumentException("Invalid ledger advancement: " + result.Diagnostics[0].Code, nameof(document));
        return advance!;
    }

    static DocumentValidationResult Validate(IngestionLedgerAdvance advance, ExecutionProvenance origin)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(advance.Address);
            ArgumentNullException.ThrowIfNull(advance.Definition);
            ArgumentNullException.ThrowIfNull(advance.Publication);
            advance.Address.Validate();
            IngestionLedgerAddress.Require(advance.Publication.PublicationId);
            IngestionLedgerAddress.Require(advance.Publication.ContentFingerprint);
            IngestionLedgerAddress.Require(advance.Publication.ReceiptReference);
            if (advance.ExpectedRevision is < 0 or long.MaxValue) return Error("revision", "Expected revision must be nonnegative with room to advance.");
            if (advance.Isolation is { } policy && (!policy.IsValid() || advance.Position is not IngestionCursorPosition))
                return Error("isolation", "An isolation policy requires valid fields and a cursor position.");
            if (advance.Migration is { } change)
            {
                if (change.PreviousCommand is null || advance.ExpectedRevision == 0 || advance.Position is not IngestionCursorPosition ||
                    advance.Publication != change.Marker(advance.ExpectedRevision, advance.Definition))
                    return Error("migration", "Invalid checkpoint migration marker or position.");
                change.Verify(advance.Definition, origin);
            }
            return ValidatePosition(advance.Position);
        }
        catch (ArgumentException) { return Error("identity", "Ledger scope, definition and publication evidence must be complete valid identities."); }
    }

    internal static DocumentValidationResult ValidatePosition(IngestionPosition? position)
    {
        try
        {
            switch (position)
            {
                case IngestionDateRangePosition range when range.EndExclusive > range.StartInclusive:
                    break;
                case IngestionCursorPosition cursor:
                    IngestionLedgerAddress.Require(cursor.Format);
                    if (cursor.Token is { } token && (token.Length == 0 || IngestionLedgerAddress.StrictUtf8.GetByteCount(token) > 16384))
                        return Error("cursor", "Cursor must be nonempty and bounded to 16384 UTF-8 bytes, or null for source exhaustion.");
                    if (cursor.ValidUntilUtc is { } expires && expires.Offset != TimeSpan.Zero)
                        return Error("cursor", "Cursor expiry must be UTC.");
                    break;
                default: return Error("position", "Declare an opaque cursor or a nonempty half-open date range.");
            }
            return DocumentValidationResult.Valid;
        }
        catch (ArgumentException) { return Error("identity", "Ledger scope, definition and publication evidence must be complete valid identities."); }
    }

    static DocumentValidationResult Error(string code, string message) =>
        new([new("integrations.ledger." + code, DiagnosticSeverity.Error, message, "/definition")]);
}
