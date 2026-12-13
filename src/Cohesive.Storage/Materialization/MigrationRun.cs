using Cohesive.Model;
using Cohesive.Relations.Migrations;

namespace Cohesive.Storage.Materialization;

/// <summary>Affinity of one offline transfer to its immutable plan, repeatable source cut and isolated candidate.</summary>
/// <param name="Mapping">Semantic mapping fingerprint.</param>
/// <param name="Plan">Bound plan fingerprint.</param>
/// <param name="Cut">Unique identity of the retained source snapshot.</param>
/// <param name="Generation">Exclusive candidate generation.</param>
public sealed record MigrationRun(string Mapping, string Plan, string Cut, MaterializationGenerationId Generation)
{
    /// <summary>Compares a full readback with an independent reference at the same retained cut.</summary>
    /// <param name="position">Final transfer checkpoint.</param>
    /// <param name="expected">Full reference evaluation under exclusive snapshot ownership.</param>
    /// <param name="candidate">Complete independent scan under writer exclusion.</param>
    /// <returns>Run-bound evidence issued only after full parity.</returns>
    /// <exception cref="InvalidOperationException">Run, count, gap or keyed parity checks failed.</exception>
    public MigrationParityReceipt Verify(MigrationCheckpoint position, MigrationReference expected,
        IEnumerable<KeyValuePair<string, ObservationValue>> candidate)
    {
        if (position.Run != this || position.Roots != expected.Rows.Count)
            throw new InvalidOperationException("Verification checkpoint differs from the expected scope.");
        expected.Verify(candidate);
        return new(this, position.Roots);
    }

    /// <summary>Transfers complete pages from the same ordered snapshot, checkpointing only acknowledged pages.</summary>
    /// <param name="pages">Full deterministic enumeration from page zero, including on resume.</param>
    /// <param name="write">Idempotent write returning after durable acknowledgement.</param>
    /// <param name="checkpoint">Persists the checkpoint atomically under exclusive run ownership.</param>
    /// <param name="resume">Last trusted checkpoint for this exact run, or null for a fresh generation.</param>
    /// <param name="cancellationToken">Stops enumeration and writes.</param>
    /// <returns>Final acknowledged position for subsequent independent verification.</returns>
    /// <exception cref="InvalidOperationException">Run affinity, coverage, size or lookup evidence is invalid.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public async Task<MigrationCheckpoint> TransferAsync(IAsyncEnumerable<MigrationReference> pages,
        Func<string, ObservationValue, CancellationToken, Task> write,
        Func<MigrationCheckpoint, CancellationToken, Task> checkpoint,
        MigrationCheckpoint? resume = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(Mapping) || string.IsNullOrWhiteSpace(Plan) || string.IsNullOrWhiteSpace(Cut)
            || string.IsNullOrWhiteSpace(Generation.Value) || resume is not null && resume.Run != this)
            throw new InvalidOperationException("Migration affinity mismatch.");
        var position = new MigrationCheckpoint(this, 0, 0);
        var resumed = resume is null || resume == position;
        HashSet<string> keys = new(StringComparer.Ordinal);
        await foreach (var page in pages.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (!page.Gaps.IsEmpty) throw new InvalidOperationException($"Unresolved migration path: {page.Gaps[0]}");
            if (page.Rows.Count is 0 or > 100 || position.Pages >= 100 || keys.Count + page.Rows.Count > 1000)
                throw new InvalidOperationException("Migration page or scope limit exceeded.");
            foreach (var key in page.Rows.Keys)
                if (!keys.Add(key)) throw new InvalidOperationException($"Repeated root '{key}'.");
            position = new(this, position.Pages + 1, keys.Count);
            if (!resumed)
            {
                resumed = resume == position;
                continue;
            }
            foreach (var (key, value) in page.Rows)
                await write(key, value, cancellationToken).ConfigureAwait(false);
            await checkpoint(position, cancellationToken).ConfigureAwait(false);
        }
        if (!resumed) throw new InvalidOperationException("Checkpoint is outside the enumerated snapshot.");
        return position;
    }
}

/// <summary>Number of fully acknowledged pages and roots for an exact migration run.</summary>
/// <param name="Run">Run affinity.</param>
/// <param name="Pages">Acknowledged page count.</param>
/// <param name="Roots">Acknowledged root count.</param>
public sealed record MigrationCheckpoint(MigrationRun Run, int Pages, int Roots);

/// <summary>Offline parity evidence under the supplied snapshot and generation ownership.</summary>
/// <param name="Run">Verified mapping, plan, cut and generation.</param>
/// <param name="Roots">Number of matching root identities.</param>
public sealed record MigrationParityReceipt(MigrationRun Run, int Roots);
