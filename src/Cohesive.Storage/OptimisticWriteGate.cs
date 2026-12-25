namespace Cohesive.Storage;

/// <summary>
/// Coordinates local optimistic writers and passes a committed revision to the next waiting writer.
/// </summary>
/// <typeparam name="TKey">Stable identity including partition, authority scope and resource.</typeparam>
/// <typeparam name="TRevision">Immutable version value validated by the conditional write.</typeparam>
/// <remarks>
/// Share one instance among writers. Use only if the preliminary read supplies just an expected
/// version. A hint cannot authorize access or replace the transaction's version check, existence
/// check or business rules. Always read fresh after a conflict, even if another hint is available.
/// Other processes can still commit between attempts. Like <see cref="KeyedAsyncLock{TKey}"/>,
/// acquisition is non-reentrant and does not guarantee FIFO ordering. No idle key is retained.
/// </remarks>
public sealed class OptimisticWriteGate<TKey, TRevision>
    where TKey : notnull
    where TRevision : struct
{
    readonly KeyedAsyncLock<TKey> gate = new();

    /// <summary>Enters one local read and conditional write attempt.</summary>
    /// <param name="key">Identity used by all cooperating writers for this resource.</param>
    /// <param name="cancellationToken">Cancels the wait only, leaving the current holder intact.</param>
    /// <returns>An exclusive lease. Dispose it on every exit, including exceptions and conflicts.</returns>
    /// <exception cref="ArgumentNullException">The key is null.</exception>
    /// <exception cref="OperationCanceledException">The wait was cancelled.</exception>
    public async ValueTask<Lease> AcquireAsync(TKey key, CancellationToken cancellationToken = default) =>
        new(await gate.AcquireAsync(key, cancellationToken).ConfigureAwait(false));

    /// <summary>One write attempt. Copies share the same single-release ownership.</summary>
    public readonly struct Lease : IDisposable
    {
        readonly KeyedAsyncLock<TKey>.Lease? inner;

        internal Lease(KeyedAsyncLock<TKey>.Lease inner) => this.inner = inner;

        /// <summary>
        /// Previous owner's committed version, or null on first use, after an idle period
        /// or after an unpublished result. Always treat it as a possibly stale hint.
        /// </summary>
        public TRevision? PreviousRevision => inner?.Previous is TRevision value ? value : null;

        /// <summary>Releases ownership with a hint for the next queued attempt.</summary>
        /// <param name="revision">Version established by a successful commit, never a proposed version.</param>
        /// <exception cref="ObjectDisposedException">The lease was never acquired or already released.</exception>
        public void ReleaseCommitted(TRevision revision) =>
            (inner ?? throw new ObjectDisposedException(nameof(Lease))).ReleaseWith(revision);

        /// <summary>Releases without publishing a revision. Does nothing after release.</summary>
        public void Dispose() => inner?.Dispose();
    }
}
