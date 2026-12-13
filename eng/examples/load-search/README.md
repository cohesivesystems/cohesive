# Paged Load Search

Run `eng/examples/load-search/run.sh` with .NET 10 and Docker Compose. It starts disposable PostgreSQL and MongoDB services on loopback, verifies the documents and removes the services. See [Program.cs](Program.cs) for the service bindings and the typed relation.

A facility rename affects loads through their stops. The application reads a keyset page of loads in PostgreSQL. The compiled relation supplies the distinct load IDs for a stop query and then the distinct facility IDs for a MongoDB query. Both backfill and targeted refresh use the same call.

```csharp
var page = await relation.ReadPageAsync(roots, sources, limit);
```

For each page, replace documents and lookup dependencies together in a PostgreSQL transaction. The reverse index is ordered by source, lookup key and root. A facility change pages through that index, so three loads at a shared facility can be refreshed two at a time. Even an absent facility produces a dependency. An inverse collection depends on the owner key even when empty. A stop move requires both owner IDs from the change. The check deletes a facility after a move and compares the final documents with a fresh rebuild at a different page size.

## Boundaries

* The example uses one partition, one relation revision and one writer with settled sources. SQL temporary tables demonstrate the index layout for this session. Change delivery is simulated. There is no durable checkpoint, concurrent rebuild, cross-store snapshot or Elasticsearch publication here. Use authoritative root reads for mutable or deleted loads. The example keeps the load set fixed and selects IDs alone.
* Each source supplies complete matches with global string IDs. The driver requests one extra row to detect overflow. The SDK caps each input and the total dependency count, and retains the interpreter's execution bounds. Overflow fails the page. A row count does not bound encoded bytes. Readers must throw on partial responses.
* This helper uses one CLR type per traversal, scalar string references and optional-null handling. Dependency keys describe reads, so some updates can cause redundant refreshes. A durable implementation must scope source identifiers by relation version and partition. Keep dependencies even for filtered-out roots when they could become visible again. This projection emits exactly one document per load.
* [The twelve-input test](../../../src/Cohesive.Relations.Tests/LoadSearchPageTests.cs) covers shared preferences, equipment type, carrier profile, facilities and four sibling collections with in-process readers. The canonical interpreter can still multiply intermediate rows across sibling collections. Test representative fan-out before using this shape at scale. Children use ordinal identity order here.
* The page reader reuses the existing Relations evaluator and has no provider dependencies. Storage's partitioned rebuild and inverse impact plans remain separate. This example trades reverse source queries for additional indexed writes and an atomic replacement requirement.
