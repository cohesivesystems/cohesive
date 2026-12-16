# Storage routing in Lean

A reservation has an ID and a SKU. To place a new reservation by SKU, a
writer can read the SKU from the row. To fetch that row by reservation ID,
the repository would need the row before it knew where to look. Changing
the database cannot supply that missing input.

[Storage](../Cohesive/Storage.lean) separates three questions.

1. **Which row?** The exact entity declaration supplies its schema, logical
   partition and ID selectors. The application binds the trusted scope for
   ordinary operations and requires a commit protocol.
2. **Where can it be found?** A typed storage expression produces physical
   partition components. The compiler derives the inputs available at point
   lookup and checks the declaration against the application.
3. **Can the deployment do this?** [Deployment](../Cohesive/Deployment.lean)
   selects one resource per root, checks the adapter boundary, then discharges
   obligations for receipts, creation and concurrency. The host independently
   checks the resulting placements and demands before admitting traffic.

## Fulfillment

[Mixed](../Examples/Mixed.lean) binds the same [application](../Examples/Benchmark.lean)
as the PostgreSQL-only deployment. The connection name identifies a resource.
The deployment's resource list owns its configuration. The host supplies credentials.

```lean
open scoped Cohesive.ExpressionSyntax
open Cohesive.Infra Cohesive.Realization Benchmark

def mixed := realize service { localInfra with
  id := "fulfillment/mixed"
  resources := [.postgres database, stockAccount]
  placements := [
    store Order (.postgres database),
    store InventoryItem stockAccount
      (partitionBy := .field (path% partition))
      (independent := independentReads),
    store Reservation (.postgres database)] }
```

`store` defaults to the entity's partition field, shown explicitly for
inventory. Omitting a binding inherits the PostgreSQL coordinator and the
same selector. An explicit coordinator binding preserves journal eligibility.
Every remote scan needs exact query consent. Here only `details` reads
inventory, so the join can combine independent observations from PostgreSQL
and Cosmos. Neither the join nor the workflow has a cross-store snapshot.

To inspect the effective owner, origin, scope, partition components and
declared consent, evaluate this in a Lean file importing `Examples.Mixed`.

```lean
#eval match mixed.storagePlan with
  | .ok routes => Lean.toJson routes
  | .error issue => Lean.toJson issue
```

Decisions follow application module order. Missing resources, repeated
owners, stale revisions and contract changes under an existing revision
fail admission. Contract comparison includes key selectors, field order,
enum definitions and refinements. `mixed.assurance` checks the storage
obligations. Export also compares the consent list with the actual linked
scan operators, including correlated children. See the
[conditional proof](../Examples/Proofs/Realization.lean) and
[host qualification](../../rust/examples/REALIZATION.md).

## Point routing

| Physical expression | Write input | Point input | Current host profile |
| --- | --- | --- | --- |
| `.field (path% partition)` on inventory | Logical scope | Logical scope | Supported |
| `.fixed "local"` | Literal after scope check | Same literal | Only when equal to application scope |
| `.field (path% sku)` on inventory | SKU | Entity ID | `unsupportedPartition` |
| `.field (path% sku)` on reservation | SKU | Missing | `pointNeedsField ["sku"]` |
| `.pair (.field (path% partition)) (.field (path% id))` on reservation | Both components | Scope and ID | `unsupportedPartition` |

Only required text fields can be selected. Paths preserve segment boundaries.
Pairs keep an ordered list of components, so a provider can later define an
unambiguous native encoding. `Partition.agree` proves that whenever a point
plan exists, its interpretation agrees with writing any row at that logical
address. This includes rejecting an observation from another scope even if
the physical key is fixed. [Routing examples](../Examples/Proofs/Storage.lean)
exercise both directions and the rejection cases.

The current `postgres-serial/3` protocol derives the physical partition from
the scope. Lean projects equivalent coordinator choices to the implicit
default and exports only the remote placements. The executable artifact
pins effective behavior. Source provenance remains visible in the Lean
plan. Admitting another route requires an explicit host protocol, independent
Rust validation, migration rules and qualification of reads, writes,
receipts, replay and scans. A full decision route carrying a path partition
remains a separate operation. This model does not authenticate callers.

## Reconciliation with C# and Aspire First

- [IEntityStorageBinding](../../src/Cohesive.Storage/IEntityStorageBinding.cs)
  and [EntityStorageRegistration](../../src/Cohesive.Storage/EntityStorageRegistration.cs)
  tie repository access and query acquisition to one observation contract.
  Lean checks that contract before erasing typed paths. The
  [placement tests](../../src/Cohesive.Adapters.Aspire.Tests/ApplicationStoragePlacementTests.cs)
  also motivate comparing definitions independently of builder identity.
- [EntityPartitionKeyPolicy](../../src/Cohesive.Storage/EntityPartitionKeyPolicy.cs)
  distinguishes fixed, observation ID, field-derived and custom policies.
  Lean can recognize key fields statically and explain a missing point input.
  Arbitrary host callbacks cannot cross the portable boundary. The
  [lookup tests](../../src/Cohesive.Tests/Api/ServiceLookupBindingTests.cs)
  illustrate the cost of assuming a point route exists.
- [Aspire First](../../eng/examples/aspire-first/PostgresCosmosWorker/PostgresCosmosStorage.cs)
  puts orders and reservations in PostgreSQL. Its
  [Cosmos binding](../../src/adapters/Cohesive.Adapters.Cosmos/CosmosEntityStorageBinding.cs)
  validates the native partition path and uses bounded acquisition. Its limits
  cover enumeration, keys, chunks and pages. The Rust emulator profile uses
  a single conditional item for pre-seeded inventory and its receipts, with
  row and byte limits. It has no native multi-item batch, per-SKU partitioning,
  remote creation, remote serialized commands or mixed-store recovery journal.
  Local emulator checks cannot establish live Azure guarantees.
