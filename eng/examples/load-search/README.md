# Paged Load Search

Run `eng/examples/load-search/run.sh` with .NET 10 and Docker Compose. It creates disposable PostgreSQL and MongoDB services on loopback, runs [the checks](Program.cs) and removes the services. [LoadSearch.cs](LoadSearch.cs) contains the entire application binding and typed relation.

```csharp
var view = LoadSearch.Bind(sql, facilities);
await view.InitializeAsync(ct);
await view.BackfillAsync(ct);

// Process each delivered change after the source write settles.
await view.ApplyAsync(oldFacility, newFacility, ct);
await view.ApplyAsync(oldStop, newStop, ct);
var route = await view.GetAsync("a", ct);
```

## Ownership

* The application binds a PostgreSQL root table, a batched stop query and a MongoDB facility lookup. It declares the route projection, sets bounds, and supplies before and after images. Pass null for the missing side of an insert or delete.
* Relations uses the compiled traversal to request distinct keys and keep root ownership even for missing facilities and empty collections. It uses facility identity for a facility change, and both owner keys for a stop move.
* [The PostgreSQL adapter](../../../src/adapters/Cohesive.Adapters.Postgres/PostgresRootedView.cs) owns root pagination, ordered reverse lookups, authoritative rereads and transactional replacement of JSON documents, dependency rows and backfill progress. A filtered root retains a null body and its dependencies. A deleted root loses both.

## Publication and recovery

Use a dedicated open PostgreSQL session per worker, including separate connections for the rebuild and the live writer. Use the same view name for compatible plan revisions of a partition. The root key must be unique nonempty text with a C-collated index. Bind the same identity in the root reader and document projection.

| State | GetAsync | ApplyAsync |
| --- | --- | --- |
| No published generation for this plan | Throws | Throws |
| Rebuilding or interrupted | Serves the published plan | Updates the published plan and records pending lookups for the build |
| Published and idle | Returns the document, or null for a missing or filtered root | Refreshes affected roots, including zero for an unrelated change |

### Throughput and replay

Deliver committed changes through the currently published plan. **One live change runs at a time per view.** The write lock covers provider reads, every affected page, and the pending keys for the build. This keeps the entire change atomic. A slow provider or high fan-out delays the next change, build registration, cutover and abort. With a mean lock hold of 200 ms, for example, the upper bound is about five changes per second for that view. This example assumes continuous demand and zero overhead between changes. Smaller pages bound memory but do not shorten the transaction to one page. Use provider timeouts and measure change latency at realistic fan-out.

Private scans and replay read providers outside the write lock. The scan commits each page with its cursor. Each replay round captures the highest pending receipt and handles only receipts through that point. All incompatible lookup paths in that round share one paginated rescan. Root changes still replay individually so a deleted root cannot survive a scan of current data. A new change to a key being replayed gets a new receipt and stays pending for the next round.

Publication rechecks the queue under the write lock and retires the previous generation atomically. If the queue is still busy after `maxReplayRounds` (default 8), `BackfillAsync` throws with the generation ID and keeps the live generation published. Resume the private build after write pressure falls, or discard it. The cap bounds rounds per invocation. The number of pages in each round depends on the work already pending.

A successful cutover covers changes committed through this adapter before publication. Retry an unacknowledged change against the current plan if cutover won the race. The caller still owns feed delivery, ordering and acknowledgements. There is no cross-store snapshot or automatic CDC. Keep sources settled during initial load and for inputs only available to the new plan, or retain those events for delivery after publication. Budget for two generations, pending keys, and possible replay lag under sustained writes.

### Recovering an interrupted build

A nonblocking PostgreSQL session lease permits one scanner per view. Acquisition checks cancellation before dispatch and again after the grant response. Cancellation after a grant releases that lock and leaves the borrowed session and its pool open. A restart with the same revision resumes scan and replay. An idle build from another deployment can be inspected through the live binding. To deliberately discard that build, pass its observed generation ID.

```csharp
var pending = await view.PendingBackfillAsync(ct);
// Once the operator identifies this build as abandoned
if (pending is Guid abandoned)
    await view.AbortBackfillAsync(abandoned, ct);
```

Abort refuses an active worker. A stale ID returns false. Deletion cascades to that build's private documents, dependencies and pending keys. Published data stays available. Start a new backfill after discard.

## Storage and bounds

The target tables default to the root table's schema. Set `storageSchema` to select another existing schema. Initialize the adapter before use. Stop v1 workers before upgrading. Initialization migrates v1 to v2 under a transaction lock, preserving published rows and cursors. Unknown versions fail. For the unversioned draft from 1d39dece, use a fresh storage schema and backfill before switching readers. The old assembly-qualified keys cannot reliably identify traversal inputs. Initialization never drops or silently adopts those tables.

`RootedPageLimits` separates root page size, rows per source, dependency pairs and interpreter execution rows. `ConcurrentReads` defaults to 1 for shared connections. Raise it for independent readers with their own connections. The runtime batches ready traversals, awaits their reads and admits results in deterministic order. Readers must reject incomplete responses. This example requests one extra row for overflow detection. Row bounds do not cap encoded bytes.

## Coverage

The live case covers Load → Stop → Facility. [PostgreSQL CI coverage](../../../src/Cohesive.Tests/Storage/Conformance/PostgresRootedViewTests.cs) changes a projection, rejects a dependency write on page two, reconnects, resumes and verifies cleanup. Other tests cover concurrent writes during scan and replay, competing workers, guarded abort, merged fallback scans, replay exhaustion and resume, and lease cancellation. [The twelve-input test](../../../src/Cohesive.Relations.Tests/LoadSearchPageTests.cs) exercises concurrent reads and four sibling collections in process. Global string IDs and one CLR type per traversal are required for typed binding. Each persisted dependency uses its compiled traversal input ID. Children use ordinal identity order. Sibling joins can multiply intermediate rows.

The adapter trades reverse source queries for indexed writes in PostgreSQL. Storage's partitioned rebuild, inverse impact plans and Elasticsearch publication remain separate.
