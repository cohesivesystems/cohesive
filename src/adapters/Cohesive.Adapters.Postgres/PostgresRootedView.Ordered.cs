using Cohesive.Model;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Delivery contract of the stream feeding a rooted view across all inputs.</summary>
public sealed class RootedChangeSource
{
    RootedChangeSource(int capacity) => MaxCachedRoots = capacity;

    /// <summary>Refresh from committed sources. No ordering or retained pages are assumed.</summary>
    public static RootedChangeSource Invalidations { get; } = new(0);

    /// <summary>Declare complete, immutable before and after images delivered in source
    /// order across every input. Partition-local ordering alone is insufficient.</summary>
    /// <param name="maxCachedRoots">Maximum committed single-root pages retained per worker.</param>
    /// <returns>A contract enabling ordered updates through ApplyAsync.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The capacity is not positive.</exception>
    public static RootedChangeSource Ordered(int maxCachedRoots)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCachedRoots);
        return new(maxCachedRoots);
    }

    /// <summary>Maximum cached roots for ApplyAsync. Zero means invalidations.</summary>
    public int MaxCachedRoots { get; }
}

/// <summary>Worker-local counters for committed single-root ordered refreshes.</summary>
/// <param name="Roots">Retained pages, including entries awaiting row-version validation.</param>
/// <param name="Patched">Successful version-checked patches.</param>
/// <param name="Reacquired">Single-root refreshes that went to source.</param>
/// <param name="Evicted">Pages evicted to respect capacity, excluding generation resets.</param>
public readonly record struct RootedCacheStatistics(int Roots, long Patched, long Reacquired, long Evicted);

public sealed partial class PostgresRootedView<TRoot, TDocument>
{
    /// <summary>Contract for ApplyAsync. The default refreshes from current source rows.</summary>
    public RootedChangeSource ChangeSource
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    } = RootedChangeSource.Invalidations;

    /// <summary>Read after delivery completes on the dedicated worker.</summary>
    public RootedCacheStatistics CacheStatistics => new(pages.Count, patched, reacquired, evicted);

    sealed record PublishedPage(string Root, long Transaction,
        RootedRelation<TDocument>.ProjectionCache Cache, ObservationValue Body);
    readonly Dictionary<string, LinkedListNode<PublishedPage>> pages = new(StringComparer.Ordinal);
    readonly LinkedList<PublishedPage> recency = new();
    Guid cachedGeneration;
    long patched, reacquired, evicted;

    sealed class OrderedDelivery(int capacity)
    {
        internal readonly int Capacity = capacity;
        internal Guid Generation;
        internal long Transaction;
        internal RootedRelation<TDocument>.InputEdit? Edit;
        internal readonly Queue<PublishedPage> Staged = new();
        internal long Patched, Reacquired;

        // Reverse pages visit distinct roots. Bound the pending set even when a
        // delivery affects more roots than fit in the committed cache.
        internal void Stage(PublishedPage page)
        {
            if (Staged.Count == Capacity) Staged.Dequeue();
            Staged.Enqueue(page);
        }
    }

    // Reads never promote entries. Rollback must preserve both contents and LRU order.
    void CommitPages(OrderedDelivery delivery)
    {
        if (cachedGeneration != delivery.Generation)
        {
            pages.Clear();
            recency.Clear();
            cachedGeneration = delivery.Generation;
        }
        patched += delivery.Patched;
        reacquired += delivery.Reacquired;
        foreach (var page in delivery.Staged)
        {
            if (pages.Remove(page.Root, out var old)) recency.Remove(old);
            if (pages.Count == delivery.Capacity)
            {
                pages.Remove(recency.First!.Value.Root);
                recency.RemoveFirst();
                evicted++;
            }
            pages.Add(page.Root, recency.AddLast(page));
        }
    }

    /// <summary>Publish one ordered change, reusing a single-root page when its
    /// published row and relationship keys are still current.</summary>
    /// <remarks>Use complete, immutable before and after images delivered in source order
    /// across all inputs, after source commit. Acknowledge only after success. Prefer declaring the source on the view and calling
    /// <see cref="ApplyAsync{T}"/>. This explicit operation retains one root by default. Like ordinary publication, this requires a dedicated connection.
    /// A restart, another writer or a generation change can force fresh acquisition.</remarks>
    /// <typeparam name="T">The changed root or traversal type.</typeparam>
    /// <param name="before">Previous image, absent for an insert.</param>
    /// <param name="after">New image, absent for a delete.</param>
    /// <param name="ct">Cancellation before commit.</param>
    /// <returns>Number of affected roots.</returns>
    /// <exception cref="InvalidOperationException">No generation has been published.</exception>
    /// <exception cref="RootedViewRevisionChangedException">Rebind to the published revision and retry.</exception>
    public async Task<long> ApplyOrderedAsync<T>(T? before, T? after, CancellationToken ct = default) where T : class
    {
        var delivery = new OrderedDelivery(Math.Max(1, ChangeSource.MaxCachedRoots));
        await using var transaction = await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        var count = await ApplyCore(transaction, before, after, null, ct, delivery);
        await transaction.CommitAsync(ct);
        CommitPages(delivery);
        return count;
    }

    // ApplyCore already holds the write gate, checked the revision and logged any pending replay.
    async Task RefreshOrdered(Guid generation, string id, OrderedDelivery delivery, CancellationToken ct)
    {
        if (cachedGeneration == generation && pages.TryGetValue(id, out var node) && node.Value is { } prior
            && delivery.Edit is { Before: { } before, After: { } after } edit
            && before.Key == after.Key && before.Id == after.Id
            && (relation.TryPatchParent(edit, sources, prior.Cache, out var next, out var delta)
                || relation.TryPatchChild(edit, sources, prior.Cache, limits, out next, out delta)))
        {
            // Successful patches preserve all memberships. An intervening writer can
            // change an unprojected key without changing the body. Compare the tuple
            // version, bounding the full transaction distance to exclude xid wrap.
            var body = ObservationValue.Changes.Apply(prior.Body, delta);
            var dto = relation.ToDto(body);
            if (documentId(dto) != id)
                throw new InvalidOperationException("A document identity must be its root key.");
            await using var patch = Command($"""
                update {store}.cohesive_root_documents set body=$3::jsonb
                where scope=$1 and root=$2 and xmin::text::bigint=($4::bigint % 4294967296)
                    and pg_current_xact_id()::text::bigint - $4 between 1 and 2147483647
                returning pg_current_xact_id()::text::bigint
                """, generation, id, System.Text.Json.JsonSerializer.Serialize(dto), prior.Transaction);
            if (await patch.ExecuteScalarAsync(ct) is long version)
            {
                delivery.Patched++;
                delivery.Stage(new(id, version, next, body));
                return;
            }
        }

        delivery.Reacquired++;
        var roots = await ReadOwners([id], ct);
        var cache = new RootedRelation<TDocument>.ProjectionCache();
        ObservationValue? projection = null;
        var page = await relation.ReadPageAsync(roots, sources, limits, retainDependency, ct,
            next: cache, captureSingle: value => projection = value);
        await PersistPage(generation, [id], WriteMode.Atomic, page, ct);
        if (projection is { } projected && cache.Orders.Count != 0)
            delivery.Stage(new(id, delivery.Transaction, cache, projected));
    }
}
