# Paged Load Search

Run `bash eng/examples/load-search/run.sh` with .NET 10 and Docker Compose. It starts disposable PostgreSQL 16 and a single-member MongoDB 8 replica set on loopback, runs [the checks](Program.cs) and removes both services. [LoadSearch.cs](LoadSearch.cs) declares the typed relation. [FacilitySync.cs](FacilitySync.cs) subscribes to committed MongoDB changes.

## Automatic facility synchronization

On a fresh partition, enable MongoDB change stream pre- and post-images when creating the collection. Provision the subscription **before the first backfill**. Create the PostgreSQL storage schema first. The example uses `LoadSearch.StorageSchema` (`load_search`) for both the rooted view and its single facility checkpoint. The source tables stay in `public`.

```csharp
await using var operators = NpgsqlDataSource.Create(connectionString + ";Pooling=false;Enlist=false");
var sync = new FacilitySync(sql, facilities, operators);
await sync.InitialView.InitializeAsync(ct);
await sync.ProvisionAsync(ct);
await sync.InitialView.BackfillAsync(ct);
```

After publication, run the subscriber on a dedicated open PostgreSQL connection. On restart, resume any interrupted initial scan first and then start the subscriber directly. Retrying provisioning preserves the stored token and checks the collection namespace and dependency fingerprint. The token belongs to the facility feed in this storage partition. The checkpoint records the initial projection revision and then the revision that last applied an event. Idle watermarks leave it unchanged.

For a compatible projection change, register the deployed selectors before consuming the stream. For example, the default binding uses `Facility.Name` and this second binding uses `Facility.DisplayName`. Both read the same collection and use the same identity and dependency routes.

```csharp
var subscriber = new FacilitySync(workerSql, facilities, operators);
subscriber.Register(f => f.DisplayName);
await foreach (var affected in subscriber.FollowAsync(ct))
    Console.WriteLine($"Refreshed {affected} roots");
```

`Register` checks the candidate against `InitialView.DependencyFingerprint` before adding it. This conservative comparison includes the storage partition, SQL root table and key, compiler profile, shape snapshots (including identities), relationship catalog and directed traversals. A change to a projected field within the same shapes can pass. Even an additive change to a shape can require a new partition. The subscriber checks this fingerprint again when reading or advancing the token. For the earlier draft checkpoint table without a `dependencies` column, use a fresh example partition and backfill.

Each enumerator takes a snapshot of registered bindings on its first read. Later registrations take effect on the next subscription. Only the enumerator switches its active binding. `InitialView` and the handles returned by `Register` stay pinned to their own revisions. Explicit SQL writers must select the published handle as described [below](#retrying-a-change-across-publication). Use one consumer per session and serialize database operations on that session.

Publish the new projection separately with the usual two-generation backfill. On the first event after cutover, the view checks the published revision under the write lock. If the binding changed, the subscriber rolls back, selects the registered binding by fingerprint and retries the original images once in a new transaction. No second backfill or token reset is needed.

If the binding is missing or publication changes again during retry, `RootedViewRevisionChangedException` stops consumption before the event is acknowledged. Deploy the selector matching `PublishedRevision` and restart from the existing checkpoint. Restarting with only the rejected binding will fail again. Changes to the underlying feed, partition or identity require a fresh partition.

The subscriber requests exact images in batches of up to 16 events. For each event, `ApplyInTransactionAsync` rereads the affected roots and stages the refresh. A conditional update checks the previous position, collection namespace and dependency fingerprint. **One PostgreSQL commit publishes both the refresh and the BSON resume token.** The receipt reports the affected root count after commit, including zero for unrelated changes. If the commit result is unknown, restart from the stored position. A committed change can have no observed receipt.

Pass an active read-committed transaction on the view connection. The caller owns commit and rollback. Roll back on any failure and keep the transaction short because the view write lock lasts through commit. Direct `ApplyAsync` still owns its transaction.

The driver waits up to one second per poll. Once a whole batch has been processed, the subscriber can save a changed idle watermark at most once per minute. Event commits reset that interval. Allow enough oplog retention for the interval, consumer pauses, backfill and downtime.

Run one subscriber per partition. Cancellation, source errors and incompatible checkpoints stop consumption. Restart with the same binding after transient failures. **Dropping or renaming the collection counts as source replacement**, even if another collection appears at the original name. On replacement, stream invalidation, expired history or missing required images, provision and backfill a fresh partition. Never reset a live token to the current time.

This is an example integration with eventual convergence. The MongoDB replica set must retain history and images throughout backfill and outages. Use the same deployment and primary reads throughout. The stored namespace alone cannot identify a replacement deployment. The example does not supervise retries, provide a cross-store snapshot or impose a byte limit beyond provider limits. PostgreSQL load and stop changes still use explicit delivery pending [#690](https://github.com/cohesivesystems/cohesive/issues/690).

## Typed bindings

`PostgresRootedView.For<T>` maps a flat record with one public constructor. Each constructor parameter must match a property of the same type. Physical columns follow the snake_case CLR property name. Use a unique, C-collated text key for roots. `Table<T>` takes the lookup property (the owner key on an inverse edge) and fetches up to one row beyond the source budget. A custom reader must honor the supplied take value. The built-in page check rejects overflow. The typed builder shares a session and requires sequential reads. Use explicit readers for other mappings or parallel I/O.

`Rooted<T>` tracks the current rowset. `Children` and `Optional` add left traversals with inferred relationship identities. `Project` always groups by the original root key. To sort a collection, use `child.OrderBy(i => i.Sequence)` in its mapping with a mapped Int32 or Int64 property. Equal ranks keep ordinal child identity order. Each collection can have its own order. Changing the order changes the canonical assembly and requires rebuilding the stored revision.

## Ownership

* The application binds a PostgreSQL root table, a batched stop query and a MongoDB facility lookup. It declares the route projection, sets bounds, and supplies before and after images for SQL changes. Pass null for the missing side of an insert or delete.
* Relations uses the compiled traversal to request distinct keys and keep root ownership even for missing facilities and empty collections. It uses facility identity for a facility change, and both owner keys for a stop move.
* [The PostgreSQL adapter](../../../src/adapters/Cohesive.Adapters.Postgres/PostgresRootedView.cs) owns root pagination, ordered reverse lookups, authoritative rereads and transactional replacement of JSON documents, dependency rows and backfill progress. A filtered root retains a null body and its dependencies. A deleted root loses both.

## Publication and recovery

Use a dedicated open PostgreSQL session per worker, including separate connections for the rebuild and the live writer. Use the same view name for compatible plan revisions of a partition. The root key must be unique nonempty text with a C-collated index. Bind the same identity in the root reader and document projection.

| State | GetAsync | ApplyAsync |
| --- | --- | --- |
| No published generation for this plan | Throws | Throws |
| Rebuilding or interrupted | Serves the published plan | Updates the published plan and records pending lookups for the build |
| Published and idle | Returns the document, or null for a missing or filtered root | Refreshes affected roots, including zero for an unrelated change |

### Retrying a change across publication

If a writer waited behind cutover, `RootedViewRevisionChangedException` identifies the view, the attempted revision and the revision now published. The rejected call wrote nothing. Keep the delivery unacknowledged, select the binding whose `Revision` matches `PublishedRevision`, and retry both original images in order. If the application lacks that binding, pause the consumer until it is deployed. Repeating the call on the stale binding cannot succeed.

```csharp
try
{
    await view.ApplyAsync(oldStop, newStop, ct);
}
catch (RootedViewRevisionChangedException change)
{
    // bindings is the application's registry of deployed plans for this view.
    view = bindings[change.PublishedRevision];
    await view.ApplyAsync(oldStop, newStop, ct);
}
// Only acknowledge after successful delivery.
```

### Throughput and replay

Deliver committed changes through the currently published plan. **One live change runs at a time per view.** The write lock covers provider reads, every affected page, and the pending keys for the build. This keeps the entire change atomic. A slow provider or high fan-out delays the next change, build registration, cutover and abort. With a mean lock hold of 200 ms, for example, the upper bound is about five changes per second for that view. This example assumes continuous demand and zero overhead between changes. Smaller pages bound memory but do not shorten the transaction to one page. Use provider timeouts and measure change latency at realistic fan-out.

Private scans and optimistic replay read providers outside the write lock. The PostgreSQL view binding rejects ambiguous replay routes before any database work. The scan commits each page with its cursor. Each replay round captures the highest pending receipt and handles only receipts through that point. At registration the candidate records its lookup fields by source shape. For example, when ownership changes from LoadId to Code, the live writer uses LoadId for live reads and records both Code values for candidate replay. The adapter reads the owner from each supplied change image, even when the live projection omits it. The images must contain the new owner field. Removed shapes need no invalidation. Untranslatable legacy receipts share one paginated rescan outside the gate. Root changes still replay individually so a deleted root cannot survive a scan of current data. A new change to a key being replayed gets a new receipt and stays pending for the next round.

Publication checks the queue under the same write lock as change delivery. After `maxReplayRounds` optimistic rounds (default 8), the publisher keeps the lock and processes the remaining receipts in the publication transaction. This lets a busy view finish without waiting for a quiet interval. Writers queue during this final pass. The pause depends on provider latency, remaining fan-out and cleanup cost. The final drain only processes targeted keys. If an outdated writer supplies an unknown route after optimistic replay, publication rolls back and throws `RootedViewLegacyWriterException` with the view name and pending generation ID. Stop the outdated writer and resume the build. Provider callbacks must never wait on an update to this same view. A failed final pass rolls back its acknowledgements and document changes, leaving the previous generation available and the build resumable.

A successful cutover covers changes committed through this adapter before publication. Retry an unacknowledged change against the current plan if cutover won the race. The facility subscriber owns MongoDB delivery, ordering and acknowledgements. The caller owns these for PostgreSQL. Keep sources settled during initial load and for inputs only available to the new plan, or retain those events for delivery after publication. Budget for two generations, pending keys, and possible replay lag under sustained writes.

### Recovering an interrupted build

A nonblocking PostgreSQL session lease permits one scanner per view. Backfill and abort each open a dedicated physical connection for the lease and protected root operations. The application connection can stay pooled. A supplied `operatorDataSource` must set `Pooling=false` and `Enlist=false` or binding throws `ArgumentException`. Closing the physical session releases the lease without clearing the application's pool. Use session affinity and keep operator calls outside ambient transactions.

Pass an unpooled `NpgsqlDataSource` to configure password providers, TLS settings, type mappings and physical connection initializers. Initialization checks that source. Backfill and abort validate the actual session before taking the lease. Both connections must reach the same PostgreSQL instance and database with the same effective role. Different logins can use `SET ROLE` to select that role on both sessions. Configure this on the operator source for each new connection.

The adapter compares `current_database()` and `current_user`. Only the operator takes a random transaction advisory lock. The live session checks the operator PID, database and key in `pg_catalog.pg_locks` without acquiring a lock in the caller's transaction. The probe ends before any store access and requires no visibility into other logins' statistics. A failed match raises `RootedViewOperatorMismatchException`. If the live transaction is already aborted, PostgreSQL error `25P02` propagates directly. The caller must roll back before retrying.

Without a data source, the adapter uses `CloneWithAsync` to open a new unpooled connection per operation. This fallback does not reproduce all data source settings. Temporary tables and caller session state do not transfer. Source callbacks still use the resources bound by the application.

A restart with the same revision resumes scan and replay. An idle build from another deployment can be inspected through the live binding. To deliberately discard that build, pass its observed generation ID.

```csharp
var pending = await view.PendingBackfillAsync(ct);
// Once the operator identifies this build as abandoned
if (pending is Guid abandoned)
    await view.AbortBackfillAsync(abandoned, ct);
```

Abort refuses an active worker. A stale ID returns false. Deletion cascades to that build's private documents, dependencies and pending keys. Published data stays available. Start a new backfill after discard.

## Storage and bounds

The target tables default to the root table's schema. Set `storageSchema` to select another existing schema. Initialize the adapter before use. Stop v1 and v2 workers before upgrading. Initialization migrates either version to v3 under a transaction lock, preserving published rows and cursors. Unknown versions fail. For the unversioned draft from 1d39dece, use a fresh storage schema and backfill before switching readers. The old assembly-qualified keys cannot reliably identify traversal inputs. Initialization never drops or silently adopts those tables.

`RootedPageLimits` separates root page size, rows per source, dependency pairs and interpreter execution rows. `ConcurrentReads` defaults to 1 for shared connections. Raise it for independent readers with their own connections. The runtime batches ready traversals, awaits their reads and admits results in deterministic order. Readers must reject incomplete responses. This example requests one extra row for overflow detection. Row bounds do not cap encoded bytes.

## Coverage

The live case covers Load → Stop → Facility. It renames a shared facility during an interrupted backfill, rejects a refresh inside the view transaction, rejects the checkpoint update and verifies that both failures roll back the refresh before replay after reconnect. The harness consumes one receipt at a time on the same SQL session, so explicit SQL delivery and facility refreshes never overlap. It compares every root with a clean rebuild after the subscriber catches up, then switches projections on an open cursor and verifies that late registration requires a new subscription. A mismatched checkpoint stops the next subscriber before any refresh. The harness passes a shared two-minute token to cancellable database operations. [PostgreSQL CI coverage](../../../src/Cohesive.Tests/Storage/Conformance/PostgresRootedViewTests.cs) changes a projection, rejects a dependency write on page two, reconnects, resumes and verifies cleanup. Set `COHESIVE_POSTGRES_TEST_OWNER=true` to run the role test with a PostgreSQL 14+ login that can assume `pg_database_owner`. Discovery only checks environment variables. CI opts in and requires this test to pass. Other tests cover concurrent writes during scan and replay, competing workers, guarded abort, fallback scans, a competing writer waiting through the final drain, ambiguous routes, lease cancellation and cleanup with a busy reader. [The twelve-input test](../../../src/Cohesive.Relations.Tests/LoadSearchPageTests.cs) exercises concurrent reads and four sibling collections in process. Global string IDs and one CLR type per traversal are required for typed binding. Each persisted dependency uses its compiled traversal input ID. Children use ordinal identity order. Sibling joins can multiply intermediate rows.

The adapter trades reverse source queries for indexed writes in PostgreSQL. Storage's partitioned rebuild, inverse impact plans and Elasticsearch publication remain separate.

## Testing recovery

The SDK conformance suite includes [RootedViewTestFaults](../../../src/Cohesive.Tests/Storage/Conformance/RootedViewTestFaults.cs). The [test-only project](../../testing/Cohesive.Adapters.Postgres.Testing/) packages the same source for external scorers. Never use it with live data. With a disposable store it can truncate one published lookup or advance a pending cursor from an expected checkpoint. Both operations reject incompatible storage versions and no-ops. The production adapter has no fault injection API.
