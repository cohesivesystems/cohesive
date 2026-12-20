using Cohesive.Model;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresRootedView<TRoot, TDocument>
{
    // At most one single-root page survives between calls on this worker.
    sealed record PublishedPage(Guid Generation, string Root, long Transaction,
        RootedRelation<TDocument>.ProjectionCache Cache, ObservationValue Body);
    PublishedPage? lastPage;

    sealed class OrderedDelivery
    {
        internal RootedRelation<TDocument>.InputEdit? Edit;
        internal PublishedPage? Staged;
    }

    /// <summary>Publish one ordered change, reusing the last single-root page when its
    /// published row and relationship keys are still current.</summary>
    /// <remarks>Use complete, immutable before and after images delivered in source order
    /// across all inputs, after source commit. Acknowledge only after success. Use
    /// <see cref="ApplyAsync{T}"/> for invalidations or potentially delayed, out-of-order
    /// deliveries. Like ordinary publication, this requires a dedicated connection.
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
        var delivery = new OrderedDelivery();
        await using var transaction = await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        var count = await ApplyCore(transaction, before, after, delivery, ct);
        await transaction.CommitAsync(ct);
        lastPage = delivery.Staged;
        return count;
    }

    // ApplyCore already holds the write gate, checked the revision and logged any pending replay.
    async Task RefreshOrdered(Guid generation, string id, OrderedDelivery delivery, CancellationToken ct)
    {
        if (lastPage is { } prior && prior.Generation == generation && prior.Root == id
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
                delivery.Staged = new(generation, id, version, next, body);
                return;
            }
        }

        var roots = await ReadRoots([id], ct);
        var cache = new RootedRelation<TDocument>.ProjectionCache();
        ObservationValue? projection = null;
        var page = await relation.ReadPageAsync(roots, sources, limits, retainDependency, ct,
            next: cache, captureSingle: value => projection = value);
        await PersistPage(generation, [id], WriteMode.Atomic, page, ct);
        if (projection is { } projected && cache.Orders.Count != 0)
        {
            await using var stamp = Command("select pg_current_xact_id()::text::bigint");
            var xid = (long)(await stamp.ExecuteScalarAsync(ct))!;
            delivery.Staged = new(generation, id, xid, cache, projected);
        }
    }
}
