using System.Collections.Immutable;

namespace Cohesive.Integrations;

/// <summary>One dispatch in a bounded source manifest. Identity is scoped by the feed.</summary>
/// <param name="ExternalId">Source record identifier.</param>
/// <param name="Revision">Source revision, including zero when the source uses it.</param>
/// <param name="PublishedAt">First or repeated dispatch time in UTC Unix seconds.</param>
public sealed record CursorDispatch(string ExternalId, long Revision, long PublishedAt);

/// <summary>A page in source order, including any duplicate or corrective deliveries.</summary>
/// <param name="After">Opaque continuation at page end. Null explicitly marks exhaustion on the final page only.</param>
/// <param name="Changes">Dispatches in their original order.</param>
public sealed record CursorDispatchPage(string? After, IReadOnlyList<CursorDispatch> Changes);

/// <summary>An isolated record still awaiting correction at the observed checkpoint.</summary>
/// <param name="ExternalId">Record identifier within the source.</param>
/// <param name="Revision">Exact revision awaiting correction.</param>
/// <param name="Reason">Persisted reason code.</param>
/// <param name="AgeSeconds">Elapsed whole seconds since first dispatch.</param>
public sealed record CursorCoverageIssue(string ExternalId, long Revision, string Reason, long AgeSeconds);

/// <summary>Coverage of the supplied manifest, conditional on complete and accurate dispatch evidence.</summary>
/// <param name="Announced">Distinct record revisions across the manifest.</param>
/// <param name="Processed">Distinct revisions through the committed page, including isolated failures.</param>
/// <param name="Covered">Processed revisions with no open issue, including successes beyond a gap.</param>
/// <param name="Through">Length of the contiguous covered prefix in first-dispatch order.</param>
/// <param name="LagSeconds">Age of the oldest pending or unresolved change, zero when caught up.</param>
/// <param name="Unresolved">Open issues in first-dispatch order.</param>
public sealed record CursorCoverageReport(int Announced, int Processed, int Covered, int Through,
    long LagSeconds, ImmutableArray<CursorCoverageIssue> Unresolved)
{
    /// <summary>Compare counts, lag and each issue in first-dispatch order.</summary>
    /// <param name="other">The other report, if any.</param>
    /// <returns>True when both reports describe the same coverage and issues.</returns>
    public bool Equals(CursorCoverageReport? other) =>
        other is not null && Announced == other.Announced && Processed == other.Processed
        && Covered == other.Covered && Through == other.Through && LagSeconds == other.LagSeconds
        && Unresolved.AsSpan().SequenceEqual(other.Unresolved.AsSpan());

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Announced);
        hash.Add(Processed);
        hash.Add(Covered);
        hash.Add(Through);
        hash.Add(LagSeconds);
        foreach (var issue in Unresolved.AsSpan()) hash.Add(issue);
        return hash.ToHashCode();
    }
}

/// <summary>Compile a trusted, complete, bounded dispatch manifest once for repeated read-only inspection.</summary>
public sealed class CursorCoverage
{
    readonly string format;
    readonly Dictionary<string, int> ends = new(StringComparer.Ordinal);
    readonly bool exhausted;
    readonly ImmutableArray<long> published;
    readonly long latestFirstDispatch = long.MinValue;
    readonly ImmutableArray<IngestionIssueKey> keys;

    /// <summary>Freeze first occurrences and index opaque checkpoint boundaries without ordering tokens.</summary>
    /// <param name="address">Authorized consumer identity.</param>
    /// <param name="format">Cursor format expected from this feed.</param>
    /// <param name="pages">Complete page sequence from the start of this consumer's history.</param>
    /// <exception cref="ArgumentException">Invalid identity, time, page or ambiguous continuation.</exception>
    public CursorCoverage(IngestionLedgerAddress address, string format, IEnumerable<CursorDispatchPage> pages)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(pages);
        address.Validate();
        IngestionLedgerAddress.Require(format);
        Address = address;
        this.format = format;
        var seen = new HashSet<IngestionIssueKey>();
        var records = ImmutableArray.CreateBuilder<IngestionIssueKey>();
        var times = ImmutableArray.CreateBuilder<long>();
        foreach (var page in pages)
        {
            ArgumentNullException.ThrowIfNull(page);
            ArgumentNullException.ThrowIfNull(page.Changes);
            if (exhausted || !IngestionLedgerDocuments.ValidatePosition(new IngestionCursorPosition(format, page.After)).IsValid)
                throw new ArgumentException("Invalid page boundary or page after exhaustion.", nameof(pages));
            foreach (var change in page.Changes)
            {
                ArgumentNullException.ThrowIfNull(change);
                var key = new IngestionIssueKey(address, change.ExternalId, change.Revision);
                _ = DateTimeOffset.FromUnixTimeSeconds(change.PublishedAt);
                if (!seen.Add(key)) continue;
                latestFirstDispatch = Math.Max(latestFirstDispatch, change.PublishedAt);
                records.Add(key);
                times.Add(change.PublishedAt);
            }
            if (page.After is null) exhausted = true;
            else if (!ends.TryAdd(page.After, records.Count))
                throw new ArgumentException("A continuation must identify exactly one page.", nameof(pages));
        }
        keys = records.ToImmutable();
        published = times.ToImmutable();
    }

    /// <summary>Full scope of both progress and issue evidence.</summary>
    public IngestionLedgerAddress Address { get; }

    /// <summary>Check the reporting instant against first dispatches before reading a store.</summary>
    /// <param name="asOf">Reporting instant for this manifest.</param>
    /// <exception cref="ArgumentOutOfRangeException">An announced revision first appears after the reporting instant.</exception>
    public void ValidateAsOf(DateTimeOffset asOf)
    {
        if (asOf.ToUnixTimeSeconds() < latestFirstDispatch)
            throw new ArgumentOutOfRangeException(nameof(asOf), "Dispatch is in the future.");
    }

    /// <summary>Match a checkpoint to its distinct processed records, including any unresolved issues.</summary>
    /// <param name="entry">Current ledger entry, or null before the first commit.</param>
    /// <returns>The committed prefix, or null for a checkpoint outside this manifest or format.</returns>
    /// <exception cref="ArgumentException">The checkpoint belongs to a different consumer.</exception>
    public ReadOnlyMemory<IngestionIssueKey>? ProcessedKeys(IngestionLedgerEntry? entry)
    {
        if (entry is null) return ReadOnlyMemory<IngestionIssueKey>.Empty;
        if (entry.Address != Address)
            throw new ArgumentException("Checkpoint belongs to a different consumer.", nameof(entry));
        if (entry.Position is not IngestionCursorPosition cursor || cursor.Format != format) return null;
        // A null array converts implicitly to empty ReadOnlyMemory. Keep unmatched
        // boundaries separate from a matched page that happened to be empty.
        if (cursor.Token is null)
        {
            if (!exhausted) return null;
            return keys.AsMemory();
        }
        if (!ends.TryGetValue(cursor.Token, out var count)) return null;
        return keys.AsMemory()[..count];
    }

    /// <summary>Compute coverage from one ledger observation and its complete set of open issues.</summary>
    /// <param name="entry">Checkpoint to match by cursor, never by ledger revision.</param>
    /// <param name="issues">Scoped evidence for processed keys. Absent or resolved issues are covered.</param>
    /// <param name="asOf">Reporting instant at or after the first dispatch of each announced revision.</param>
    /// <returns>Coverage, or null if the checkpoint cannot be matched.</returns>
    /// <exception cref="ArgumentException">The scope differs or the manifest contains future changes.</exception>
    public CursorCoverageReport? Evaluate(IngestionLedgerEntry? entry,
        IReadOnlyDictionary<IngestionIssueKey, IngestionIssue> issues, DateTimeOffset asOf)
    {
        ArgumentNullException.ThrowIfNull(issues);
        ValidateAsOf(asOf);
        if (ProcessedKeys(entry) is not { } prefix) return null;
        var unresolved = ImmutableArray.CreateBuilder<CursorCoverageIssue>();
        var through = prefix.Length;
        long lag = 0;
        var now = asOf.ToUnixTimeSeconds();
        for (var i = 0; i < keys.Length; i++)
        {
            var age = now - published[i];
            if (i < prefix.Length)
            {
                var key = keys[i];
                if (!issues.TryGetValue(key, out var issue) || issue.Resolved) continue;
                unresolved.Add(new(key.RecordId, key.Revision, issue.Reason, age));
                through = Math.Min(through, i);
            }
            lag = Math.Max(lag, age);
        }
        return new(keys.Length, prefix.Length, prefix.Length - unresolved.Count, through, lag, unresolved.ToImmutable());
    }
}

/// <summary>Inspect a manifest without acquiring, publishing, acknowledging or retrying work.</summary>
public interface ICursorCoverageReader
{
    /// <summary>Read committed progress and the relevant issues for one authorized consumer.</summary>
    /// <param name="coverage">Prepared source evidence.</param>
    /// <param name="asOf">Single reporting instant.</param>
    /// <param name="ct">Cancels storage reads.</param>
    /// <returns>Null when the cursor cannot be matched. Storage failures propagate.</returns>
    /// <exception cref="ArgumentNullException">The manifest is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The instant precedes a revision's first dispatch.</exception>
    ValueTask<CursorCoverageReport?> ReadAsync(CursorCoverage coverage, DateTimeOffset asOf, CancellationToken ct);
}

/// <summary>Portable point reads for stable boundaries. Separate stores do not imply a shared snapshot.</summary>
/// <param name="ledger">Owner of committed progress.</param>
/// <param name="issues">Owner of record isolation receipts.</param>
/// <exception cref="ArgumentNullException">Either store is null.</exception>
public sealed class CursorCoverageReader(IIngestionLedger ledger, IIngestionIssueStore issues) : ICursorCoverageReader
{
    readonly IIngestionLedger progress = ledger ?? throw new ArgumentNullException(nameof(ledger));
    readonly IIngestionIssueStore isolation = issues ?? throw new ArgumentNullException(nameof(issues));

    /// <inheritdoc />
    public async ValueTask<CursorCoverageReport?> ReadAsync(CursorCoverage coverage, DateTimeOffset asOf, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(coverage);
        coverage.ValidateAsOf(asOf);
        var entry = await progress.ReadAsync(coverage.Address, ct).ConfigureAwait(false);
        if (coverage.ProcessedKeys(entry) is not { } keys) return null;
        var open = new Dictionary<IngestionIssueKey, IngestionIssue>();
        for (var i = 0; i < keys.Length; i++)
        {
            var key = keys.Span[i];
            if (await isolation.FindAsync(key, ct).ConfigureAwait(false) is { Resolved: false } issue)
                open.Add(key, issue);
        }
        return coverage.Evaluate(entry, open, asOf);
    }
}
