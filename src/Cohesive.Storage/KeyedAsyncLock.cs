using System.Collections.Concurrent;

namespace Cohesive.Storage;

/// <summary>
/// Provides asynchronous mutual exclusion per key without retaining historical keys after their work completes.
/// </summary>
/// <typeparam name="TKey">Stable key that defines one exclusion scope.</typeparam>
/// <remarks>
/// A key entry remains retained while any caller holds or waits for its lease. The final lease retires and disposes
/// the entry, so storage is proportional to active or queued work rather than historical key cardinality.
/// Cancellation applies only while acquiring a lease. A returned lease owns the exclusion until disposed.
/// Use one shared instance per coordination domain and a stable key including the partition and
/// resource identity. For optimistic writes, acquire before reading the expected version and release
/// after the transaction completes, before retrying or doing unrelated work. The lock is non-reentrant.
/// It coordinates only callers sharing this instance. Keep database concurrency checks and handle
/// stale versions from other writers. Waiting callers do not hold a database connection unless the
/// caller already acquired one.
/// Different keys proceed independently. Same-key waiter fairness follows <see cref="SemaphoreSlim"/> and is not
/// guaranteed. The owner of this lock owns its entries for the lock's lifetime, but callers do not dispose the lock
/// itself because idle entries retire eagerly.
/// </remarks>
public sealed class KeyedAsyncLock<TKey>
    where TKey : notnull
{
    readonly ConcurrentDictionary<TKey, Entry> entries = [];
    int registeredLeaseCount;

    /// <summary>Number of key entries currently retained for held or queued leases.</summary>
    /// <remarks>The value is an instantaneous diagnostic snapshot when acquisitions are concurrent.</remarks>
    internal int RetainedKeyCount => entries.Count;

    /// <summary>Number of leases currently held or queued across all retained keys.</summary>
    /// <remarks>The value is an instantaneous diagnostic snapshot when acquisitions are concurrent.</remarks>
    internal int RegisteredLeaseCount => Volatile.Read(ref registeredLeaseCount);

    /// <summary>Acquires asynchronous mutual exclusion for one key.</summary>
    /// <param name="key">Key whose active and queued callers share one exclusion entry.</param>
    /// <param name="cancellationToken">Cancellation observed only while waiting to acquire the key.</param>
    /// <returns>A lease that releases the key when disposed.</returns>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> is cancelled before the lease is acquired.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    public async ValueTask<Lease> AcquireAsync(
        TKey key,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Entry entry;
        SemaphoreSlim waiters;
        while (true)
        {
            entry = entries.GetOrAdd(key, static _ => new());
            lock (entry)
            {
                if (entry.IsRetired)
                {
                    continue;
                }

                checked
                {
                    entry.ReferenceCount++;
                }
                Interlocked.Increment(ref registeredLeaseCount);
                // The first registration already has exclusive ownership. Create a
                // zero-permit queue only if someone arrives before it retires.
                if (entry.ReferenceCount == 1)
                    return new(this, key, entry);

                waiters = entry.Waiters ??= new(initialCount: 0, maxCount: 1);
                break;
            }
        }

        try
        {
            await waiters.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new(this, key, entry);
        }
        catch
        {
            ReleaseReference(key, entry, ownsLease: false);
            throw;
        }
    }

    void ReleaseReference(TKey key, Entry entry, bool ownsLease, object? handoff = null)
    {
        lock (entry)
        {
            entry.ReferenceCount--;
            Interlocked.Decrement(ref registeredLeaseCount);
            if (entry.ReferenceCount != 0)
            {
                // Hand off under the registration lock so the last cancelled
                // waiter cannot retire the semaphore while we release it.
                if (ownsLease)
                {
                    // Only the releasing owner can publish to the next successful
                    // acquisition. Cancellation never consumes or replaces a value.
                    entry.Handoff = handoff;
                    entry.Waiters!.Release();
                }
                return;
            }

            entry.IsRetired = true;
        }

        if (!entries.TryRemove(key, out var removed) || !ReferenceEquals(removed, entry))
        {
            throw new InvalidOperationException(
                "A retired keyed-lock entry was not the current entry for its key.");
        }
        entry.Waiters?.Dispose();
    }

    internal sealed class Entry
    {
        internal SemaphoreSlim? Waiters;
        internal object? Handoff;

        internal int ReferenceCount;

        internal bool IsRetired;
    }

    /// <summary>Owned same-key exclusion lease.</summary>
    public sealed class Lease : IDisposable
    {
        KeyedAsyncLock<TKey>? owner;
        readonly TKey key;
        readonly Entry entry;

        internal object? Previous { get; }

        internal Lease(KeyedAsyncLock<TKey> owner, TKey key, Entry entry)
        {
            this.owner = owner;
            this.key = key;
            this.entry = entry;
            Previous = entry.Handoff;
            entry.Handoff = null;
        }

        internal void ReleaseWith<T>(T value) where T : struct
        {
            var currentOwner = Interlocked.Exchange(ref owner, null)
                ?? throw new ObjectDisposedException(nameof(Lease));
            currentOwner.ReleaseReference(key, entry, ownsLease: true, handoff: value);
        }

        /// <summary>Releases the exclusion and its retained key reference exactly once.</summary>
        public void Dispose()
        {
            var currentOwner = Interlocked.Exchange(ref owner, null);
            currentOwner?.ReleaseReference(key, entry, ownsLease: true);
        }
    }
}
