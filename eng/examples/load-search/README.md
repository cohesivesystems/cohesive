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
* [The PostgreSQL adapter](../../../src/adapters/Cohesive.Adapters.Postgres/PostgresRootedView.cs) owns root pagination, ordered reverse lookups, authoritative rereads and transactional replacement of JSON documents, dependency rows and backfill progress. A filtered root retains a null body and its dependencies. A deleted root loses both. A complete scan includes previously indexed keys so it removes stale documents even when a delete event was missed.

## Recovery and scope

Use one serialized writer, one open connection and settled sources throughout each operation. Use a unique view name per partition and physical binding revision, including CLR source type renames. The adapter also scopes rows by compiled plan fingerprint. Initialize the adapter tables once before use. The root key must be unique nonempty text with a C-collated index. Bind the same identity in the root reader and document projection.

Rerun BackfillAsync after interruption. A new call after completion starts a fresh scan. Each page becomes visible on commit. The example rejects a dependency write on page two, verifies rollback, reconnects and processes the remaining three loads. It checks incremental results against a separately scoped rebuild at another page size. After an interrupted ApplyAsync, replay the same change before acknowledging delivery. This path has no durable change-stream offset, concurrent writer coordination, cross-store snapshot or atomic generation switch.

The live case covers Load → Stop → Facility. [The twelve-input test](../../../src/Cohesive.Relations.Tests/LoadSearchPageTests.cs) exercises four sibling collections with in-process readers. Global string IDs and one CLR type per traversal are required. Child ordering is ordinal by identity. Readers fetch one extra row to detect overflow and must reject partial responses. The row and dependency caps do not bound encoded bytes. Sibling joins can multiply intermediate rows. Measure representative fan-out before scaling up.

The page reader adds no provider dependencies to Relations. This adapter trades reverse source queries for indexed writes in PostgreSQL. Storage's partitioned rebuild, inverse impact plans and Elasticsearch publication remain separate.
