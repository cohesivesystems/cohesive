using System.Buffers;
using System.Globalization;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Relations.Migrations;

namespace Cohesive.Storage.Materialization;

/// <summary>Inclusive bounds for one buffered offline transfer. Adapter-specific bounds still apply.</summary>
public sealed record MigrationTransferLimits
{
    /// <summary>Default number of roots per native page.</summary>
    public const int DefaultPageSize = 100;

    /// <summary>Creates the limits pinned to a run.</summary>
    /// <param name="maximumRoots">Maximum number of distinct roots retained during preflight.</param>
    /// <param name="maximumPageSize">Maximum roots per nonempty page.</param>
    /// <param name="maximumPages">Maximum nonempty pages. Defaults to one page per root.</param>
    /// <exception cref="ArgumentOutOfRangeException">A bound is not positive.</exception>
    public MigrationTransferLimits(int maximumRoots = MigrationReference.DefaultMaximumRoots,
        int maximumPageSize = DefaultPageSize, int maximumPages = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRoots);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPageSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPages);
        MaximumRoots = maximumRoots;
        MaximumPageSize = maximumPageSize;
        MaximumPages = Math.Min(maximumPages, maximumRoots);
    }

    /// <summary>Maximum retained roots.</summary>
    public int MaximumRoots { get; }
    /// <summary>Maximum roots per page.</summary>
    public int MaximumPageSize { get; }
    /// <summary>Maximum pages per run.</summary>
    public int MaximumPages { get; }
}

/// <summary>Affinity of one offline transfer to its immutable plan, repeatable source cut and isolated candidate.</summary>
public sealed record MigrationRun
{
    /// <summary>Validates and pins the run identity before either transfer or verification.</summary>
    /// <param name="mapping">Semantic mapping fingerprint.</param>
    /// <param name="plan">Bound plan fingerprint.</param>
    /// <param name="cut">Unique identity of the retained source snapshot.</param>
    /// <param name="generation">Exclusive candidate generation.</param>
    /// <param name="limits">Transfer bounds, or the offline defaults when omitted.</param>
    /// <exception cref="ArgumentException">An identity is missing, blank or invalid Unicode.</exception>
    public MigrationRun(string mapping, string plan, string cut, MaterializationGenerationId generation,
        MigrationTransferLimits? limits = null)
    {
        Mapping = MaterializationContract.RequireUnicodeIdentity(mapping, nameof(mapping));
        Plan = MaterializationContract.RequireUnicodeIdentity(plan, nameof(plan));
        Cut = MaterializationContract.RequireUnicodeIdentity(cut, nameof(cut));
        MaterializationContract.RequireDefinedIdentity(generation.Value, nameof(generation));
        Generation = generation;
        Limits = limits ?? new();
    }

    /// <summary>Semantic mapping fingerprint.</summary>
    public string Mapping { get; }
    /// <summary>Bound plan fingerprint.</summary>
    public string Plan { get; }
    /// <summary>Caller-owned snapshot identity.</summary>
    public string Cut { get; }
    /// <summary>Exclusive candidate generation.</summary>
    public MaterializationGenerationId Generation { get; }
    /// <summary>Resource bounds included in checkpoint affinity.</summary>
    public MigrationTransferLimits Limits { get; }

    /// <summary>Compares a full readback with an independent reference at the same retained cut.</summary>
    /// <param name="position">Trusted final transfer checkpoint.</param>
    /// <param name="expected">Full reference evaluation under exclusive snapshot ownership.</param>
    /// <param name="candidate">Complete independent scan under writer exclusion.</param>
    /// <returns>Run-bound evidence issued only after full parity.</returns>
    /// <exception cref="InvalidOperationException">Run, count, gap or keyed parity checks failed.</exception>
    public MigrationParityReceipt Verify(MigrationCheckpoint position, MigrationReference expected,
        IEnumerable<KeyValuePair<string, ObservationValue>> candidate)
    {
        if (position.Run != this || position.Pages != position.TotalPages || position.Roots != expected.Rows.Count
            || position.Roots > Limits.MaximumRoots || position.Pages < 0 || position.Pages > Limits.MaximumPages
            || position.Pages > position.Roots || position.Roots > (long)position.Pages * Limits.MaximumPageSize
            || string.IsNullOrWhiteSpace(position.SourceDigest))
            throw new InvalidOperationException("Verification requires the final checkpoint for the expected scope.");
        expected.Verify(candidate);
        return new(this, position.Roots);
    }

    /// <summary>Preflights the complete bounded input, then checkpoints only fully acknowledged pages.</summary>
    /// <remarks>Retains all immutable pages until transfer completes. On resume the complete projected
    /// source, including page boundaries, must match. The caller must still retain the original snapshot.</remarks>
    /// <param name="pages">Full deterministic enumeration from page zero, including on resume.</param>
    /// <param name="write">Idempotent write returning after durable acknowledgement.</param>
    /// <param name="checkpoint">Persists the checkpoint atomically under exclusive run ownership.</param>
    /// <param name="resume">Last trusted checkpoint for this exact run, or null for a fresh generation.</param>
    /// <param name="cancellationToken">Stops enumeration and writes.</param>
    /// <returns>Final acknowledged position for subsequent independent verification.</returns>
    /// <exception cref="InvalidOperationException">Run affinity, source digest, coverage, size or lookup evidence is invalid.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public async Task<MigrationCheckpoint> TransferAsync(IAsyncEnumerable<MigrationReference> pages,
        Func<string, ObservationValue, CancellationToken, Task> write,
        Func<MigrationCheckpoint, CancellationToken, Task> checkpoint,
        MigrationCheckpoint? resume = null, CancellationToken cancellationToken = default)
    {
        if (resume is not null && resume.Run != this)
            throw new InvalidOperationException("Migration affinity mismatch.");
        cancellationToken.ThrowIfCancellationRequested();
        List<MigrationReference> source = [];
        HashSet<string> keys = new(StringComparer.Ordinal);
        var acknowledged = 0;
        await foreach (var page in pages.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!page.Gaps.IsEmpty) throw new InvalidOperationException($"Unresolved migration path: {page.Gaps[0]}");
            if (page.Rows.Count == 0 || page.Rows.Count > Limits.MaximumPageSize || source.Count >= Limits.MaximumPages
                || page.Rows.Count > Limits.MaximumRoots - keys.Count)
                throw new InvalidOperationException("Migration page or scope limit exceeded.");
            foreach (var key in page.Rows.Keys)
                if (!keys.Add(key)) throw new InvalidOperationException($"Repeated root '{key}'.");
            source.Add(page);
            if (source.Count == resume?.Pages) acknowledged = keys.Count;
        }

        var digest = Fingerprint(source, cancellationToken);
        var start = resume?.Pages ?? 0;
        var position = new MigrationCheckpoint(this, start, acknowledged, source.Count, digest);
        if (start < 0 || start > source.Count || resume is not null && resume != position)
            throw new InvalidOperationException("Checkpoint differs from the projected source or its page boundaries.");

        for (var index = start; index < source.Count; index++)
        {
            var page = source[index];
            foreach (var (key, value) in page.Rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await write(key, value, cancellationToken).ConfigureAwait(false);
            }
            position = position with { Pages = index + 1, Roots = position.Roots + page.Rows.Count };
            cancellationToken.ThrowIfCancellationRequested();
            await checkpoint(position, cancellationToken).ConfigureAwait(false);
        }
        return position;
    }

    static string Fingerprint(List<MigrationReference> source, CancellationToken token)
    {
        using MaterializationStableIdentity.DigestBuilder digest = new();
        digest.Append("migration-source/v1");
        var buffer = new ArrayBufferWriter<byte>();
        foreach (var page in source)
        {
            token.ThrowIfCancellationRequested();
            digest.Append(page.Rows.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var (key, value) in page.Rows.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                digest.Append(MaterializationContract.RequireUnicodeIdentity(key, nameof(source)));
                buffer.Clear();
                CanonicalJsonWriter.WriteCanonicalObservationValue(buffer, value);
                digest.AppendBytes(buffer.WrittenSpan);
            }
        }
        return digest.Complete();
    }
}

/// <summary>Trusted progress over a fully enumerated source. Persist atomically with the run identity.</summary>
/// <param name="Run">Run affinity.</param>
/// <param name="Pages">Acknowledged page count.</param>
/// <param name="Roots">Acknowledged root count.</param>
/// <param name="TotalPages">Total pages preflighted, including unacknowledged pages.</param>
/// <param name="SourceDigest">Framed SHA-256 of all page sizes, ordinal keys and canonical projected values.</param>
public sealed record MigrationCheckpoint(MigrationRun Run, int Pages, int Roots, int TotalPages, string SourceDigest);

/// <summary>Offline parity evidence under the supplied snapshot and generation ownership.</summary>
/// <param name="Run">Verified mapping, plan, cut and generation.</param>
/// <param name="Roots">Number of matching root identities.</param>
public sealed record MigrationParityReceipt(MigrationRun Run, int Roots);
