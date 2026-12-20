namespace Cohesive.Integrations;

/// <summary>Identity supplied by the host and the source record. A correction must reuse both ID and revision.</summary>
public sealed record IngestionIssueKey
{
    /// <summary>Validate the full consumer scope and bounded record identity.</summary>
    public IngestionIssueKey(IngestionLedgerAddress address, string recordId, long revision)
    {
        ArgumentNullException.ThrowIfNull(address);
        address.Validate();
        IngestionLedgerAddress.Require(recordId);
        Address = address;
        RecordId = recordId;
        Revision = revision;
    }

    /// <summary>Trusted flow, source, destination and partition.</summary>
    public IngestionLedgerAddress Address { get; }

    /// <summary>Stable record identity within the source.</summary>
    public string RecordId { get; }

    /// <summary>Source revision, independent of ledger progress.</summary>
    public long Revision { get; }
}

/// <summary>Retain the first reason code even after resolution. Never store the raw record.</summary>
public sealed record IngestionIssue(string Reason, bool Resolved);

/// <summary>Durable issue receipts. An ambiguous write must throw and prevent page advancement.</summary>
public interface IIngestionIssueStore
{
    /// <summary>Insert once. Preserve the original reason and never reopen a resolved key.</summary>
    ValueTask RecordAsync(IngestionIssueKey key, string reason, CancellationToken ct);

    /// <summary>Resolve an existing issue only. Repeats and never-invalid keys are no-ops.</summary>
    ValueTask ResolveAsync(IngestionIssueKey key, CancellationToken ct);

    /// <summary>Read the exact scoped receipt, or null when no issue exists.</summary>
    ValueTask<IngestionIssue?> FindAsync(IngestionIssueKey key, CancellationToken ct);
}

/// <summary>Source normalization result. Only a non-null reason marks a recoverable record error.</summary>
public sealed record IngestionRecord(string Id, long Revision, string? InvalidReason = null);

/// <summary>Bind source classification to a durable store. This runs at the same host boundary as page
/// normalization. The bound Process, decision table and ledger address remain unchanged.</summary>
public sealed class IngestionRecordIsolation<TRecord>
{
    readonly IIngestionIssueStore store;
    readonly Func<TRecord, IngestionRecord> classify;

    /// <summary>Classify normalized source records. Throw for unidentifiable input or uncertain failures.</summary>
    public IngestionRecordIsolation(IIngestionIssueStore store, Func<TRecord, IngestionRecord> classify)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.classify = classify ?? throw new ArgumentNullException(nameof(classify));
    }

    internal async ValueTask<PublicationDecision?> ProcessAsync(IngestionLedgerAddress address, TRecord item,
        Func<TRecord, CancellationToken, ValueTask<PublicationDecision>> publish, CancellationToken ct)
    {
        var record = classify(item) ?? throw new InvalidDataException("Missing record classification.");
        var key = new IngestionIssueKey(address, record.Id, record.Revision);
        if (record.InvalidReason is { } reason)
        {
            IngestionLedgerAddress.Require(reason);
            await store.RecordAsync(key, reason, ct).ConfigureAwait(false);
            return null; // Accounted for, without manufacturing a successful command outcome.
        }

        var decision = await publish(item, ct).ConfigureAwait(false);
        if (decision == PublicationDecision.Accepted)
            await store.ResolveAsync(key, ct).ConfigureAwait(false);
        return decision;
    }
}
