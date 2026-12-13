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

Use one serialized writer, an open connection and settled sources throughout each operation. Use a unique view name per partition and physical binding revision. The root key must be unique nonempty text with a C-collated index. Bind the same identity in the root reader and document projection.

| State | GetAsync | ApplyAsync |
| --- | --- | --- |
| No published generation for this plan | Throws | Throws |
| Backfill running or interrupted | Reads the last completed generation only when its plan matches | Throws |
| Published and idle | Returns the document, or null for a missing or filtered root | Refreshes affected roots, including zero for an unrelated change |

A new backfill writes a private generation. Run `BackfillAsync` again with the same plan to resume after interruption. Each page commits documents, traversal input IDs, lookup keys and progress together. Completion publishes the build and deletes the old generation in one transaction. A scan of an empty table publishes an empty generation. Even missed deletes disappear because only current roots enter the new generation. Allow space for both generations and account for cascading deletes at publication.

Replay an interrupted incremental change before acknowledging delivery. Incremental updates commit per page. The adapter provides no durable change-stream offset, concurrent writer coordination or cross-store snapshot.

## Storage and bounds

The target tables default to the root table's schema. Set `storageSchema` to select another existing schema. Initialize the adapter before use. Installation records schema version 1 under a transaction lock. Unknown versions fail. For the unversioned draft from 1d39dece, use a fresh storage schema and backfill before switching readers. The old assembly-qualified keys cannot reliably identify traversal inputs. Initialization never drops or silently adopts those tables.

`RootedPageLimits` separates root page size, rows per source, dependency pairs and interpreter execution rows. `ConcurrentReads` defaults to 1 for shared connections. Raise it for independent readers with their own connections. The runtime batches ready traversals, awaits their reads and admits results in deterministic order. Readers must reject incomplete responses. This example requests one extra row for overflow detection. Row bounds do not cap encoded bytes.

## Coverage

The live case covers Load → Stop → Facility. [PostgreSQL CI coverage](../../../src/Cohesive.Tests/Storage/Conformance/PostgresRootedViewTests.cs) changes a projection, rejects a dependency write on page two, reconnects, resumes and verifies cleanup. [The twelve-input test](../../../src/Cohesive.Relations.Tests/LoadSearchPageTests.cs) exercises concurrent reads and four sibling collections in process. Global string IDs and one CLR type per traversal are required for typed binding. Each persisted dependency uses its compiled traversal input ID. Children use ordinal identity order. Sibling joins can multiply intermediate rows.

The adapter trades reverse source queries for indexed writes in PostgreSQL. Storage's partitioned rebuild, inverse impact plans and Elasticsearch publication remain separate.
