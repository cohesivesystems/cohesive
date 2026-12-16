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
| `.field (path% sku)` on inventory | SKU | Entity ID | Supported |
| `.field (path% sku)` on reservation | SKU | Missing | `pointNeedsField ["sku"]` |
| `.pair (.field (path% partition)) (.field (path% id))` on reservation | Both components | Scope and ID | Supported |

Only required text fields can be selected. Paths preserve segment boundaries.
Pairs keep an ordered list of components, so a provider can later define an
unambiguous native encoding. `Partition.agree` proves that whenever a point
plan exists, its interpretation agrees with writing any row at that logical
address. This includes rejecting an observation from another scope even if
the physical key is fixed. [Routing examples](../Examples/Proofs/Storage.lean)
exercise both directions and the rejection cases.

## Executable partitions

[BySku](../Examples/BySku.lean) and [ByScopeSku](../Examples/ByScopeSku.lean)
use the same [placement declaration](../Examples/Shared/MixedInfra.lean).
Order IDs route PostgreSQL orders, and the pair of scope and reservation ID
routes PostgreSQL reservations. Only the inventory expression changes.

```lean
import Examples.Shared.MixedInfra

open scoped Cohesive.ExpressionSyntax

def bySku := Benchmark.partitioned "fulfillment/by-sku" (.field (path% sku))
def byScopeSku := Benchmark.partitioned "fulfillment/by-scope-sku"
  (.pair (.field (path% partition)) (.field (path% sku)))
```

For SKU `X` in scope `local`, the first expression produces one component
`["X"]` and the second produces `["local","X"]`. Components retain their
original order. Up to eight components are supported. Fixed tags inside a
tuple must use portable scope characters. A standalone literal must equal
the application scope and lowers to the scope selector. Row-only fields
still fail point admission. The fixed logical scope remains in the model,
row check, lock identity and storage pin even for an identity-only route.
A separate full decision route can carry a path partition. This model
does not authenticate callers.

The `postgres-serial/8` deployment carries the ordered components on each
explicit placement. A default coordinator scope route can be omitted.
The [generated codec](../Codegen/Codecs.lean) projects the same closed
component type and arity limit into Rust. The [host](../../rust/src/plan/realization.rs)
checks arity, literals, exact subjects, authority and consent before connecting.
A changed placement invalidates the storage pin. Rebuild older deployments
and provision new stores. There is no in-place repartition or journal migration.

| Target | Physical representation | Consistency boundary |
| --- | --- | --- |
| PostgreSQL | Ordered `text[]` in the primary key `(root, route, key)` | One transaction publishes state and its receipt. Serial commands lock the logical address. |
| Cosmos emulator | One string at `/partitionKey`. Scalars stay raw and tuples use compact JSON array strings. | One conditional item holds a partition's rows and receipts. Each partition has its own ETag. |

PostgreSQL uses a composite index in the existing table. Table sharding
and native hierarchical Cosmos keys remain future adapter choices.
[Durable fulfillment](../Examples/DurableFulfillment.lean) uses both identity
and tagged composite placement with a PostgreSQL journal. For an independent inventory authority,
[DurableMixed](../Examples/DurableMixed.lean) explicitly selects
`.postgresWithReceipts database`. The [recovery protocol](../../rust/RECOVERY.md#recovery-across-independent-authorities)
pins both stores and requires retained atomic command receipts.

A keyed Cosmos root stores an immutable ordered directory of its seed IDs.
Unknown IDs give absence. A missing directory member fails the operation.
The [emulator profile](../../rust/examples/REALIZATION.md#two-storage-authorities)
describes the two-pass scan, provider assumptions, capacity allocation and
failure cases. A changing item aborts the scan. The independent PostgreSQL
and Cosmos observations may be from different instants.

## Import projections

Use [`dataImport`](../Cohesive/Syntax/DataImport.lean) to declare the
arrays in one JSON document and how each root gets its initial state.
[LocalInfra](../Examples/Shared/LocalInfra.lean) assigns this value to
`imports`. The [fulfillment walkthrough](../../rust/examples/fulfillment/README.md#declare-the-import)
also shows a nested path and a lookup.

- Each entry in `sources` names one required array and its row shape.
  The names are exact JSON keys. Declare each once. Every array must
  supply a root or appear in a lookup.
- `seed Order from sales` requires the exact `importShape Order`.
  This is the entity shape without the trusted partition field.
  Use `seed Order from sales as s { … }` to assign fields explicitly
  in entity order. Each entity has one seed source and each array
  can directly seed at most one entity.
- A lookup sees its source row and a local match alias. The fallback
  sees only the source. Reusing a relation in several fields produces
  one catalog entry. Only referenced arrays enter that seed's catalog,
  in source declaration order. Seed order cannot affect the lowered plan.

The C# [seed service](../../src/Cohesive.Storage/Seeding/GenericRepositorySeedDataService.cs)
checks registered sources by name. The [mapping builder](../../src/Cohesive.Relations/Migrations/SchemaMapping.cs)
checks ownership of typed paths. Here Lean resolves aliases and checks
source names during elaboration, before linking the entity contracts.
JSON keys are case sensitive, unlike the C# source registry. This profile
has no source callbacks, skip-existing policy or updates to an existing
store. Seeding does not invoke transitions or emit events.

The syntax expands to ordinary [storage imports](../Cohesive/Storage.lean).
Keep `seedFrom` with a named `Mapping` or `seedWith` with a named
`MultiEnrichment` for reuse, composition and proofs. The
[differential fixture](../Tests/ImportCodecs.lean) compares the inline,
named and composed forms and uses Lean to compute the expected rows.

The C# [assignment model](../../src/Cohesive/Authoring/ExpressionProjectionAssignment.cs)
pairs a target field with an expression. The [relation interpreter](../../src/Cohesive.Relations/Execution/RelationQueryInMemoryInterpreter.cs)
evaluates each assignment against the original binding. Its
[compiled path](../../src/Cohesive.Relations/Execution/CompiledFieldProjection.cs)
prepares direct reads by layout. The portable host binds all supported
expressions to input slots once at deployment admission. It uses the same
expression codec, type checker and evaluator as event and interaction
projections. Source rows are immutable and independent. Missing inputs,
invalid enums or arithmetic overflow reject the whole import before writes.

### Relational imports

`seedWith` takes a [MultiEnrichment](../Cohesive/Relations/MultiEnrichment.lean).
The source and every catalog entry describe **raw arrays in one document**.
A catalog may use another root's source, the same root's source or a
supplemental array that creates no entities. Declare the same ordered shape
and enum contracts wherever a name recurs. Each root still needs its own
source. Reading raw data keeps forward and cyclic dependencies independent
of projection order. A lookup never invokes a query endpoint or opens a
database connection.

- Select required nested records with ordinary paths. Their segment lists
  survive lowering, including when a mapping copies a record before
  a second mapping reads a field from it. Identity must be a direct read
  from the source. Scope always comes from the application.
- `expect exactlyOne` fails on zero matches. `expect atMostOne` evaluates
  its source-only fallback on zero matches. Both reject two occurrences,
  even equal rows. Only the selected expression runs. Entity references
  still require a matching **projected** address in the fresh store.
- Rust decodes each declared array once, including unreferenced rows.
  It indexes direct path equality in either orientation once per lookup
  key and document. Other predicates scan in document order for each source
  row, which can cost the product of the two array sizes. Size the input
  for the whole document, decoded rows, indexes and projected state.
  This profile has no streaming or automatic truncation.

The C# [migration reference](../../src/Cohesive.Relations/Migrations/MigrationReference.cs)
and [mapping tests](../../src/Cohesive.Relations.Tests/SchemaMappingTests.cs)
use complete relationship extents and reject gaps in required paths.
The [materialization tests](../../src/Cohesive.Tests/Storage/MaterializationCurrentStateEnrichmentTests.cs)
exercise shared keys and stable source order. Here a finite file supplies
those extents. The Lean catalog binds row shapes directly, without a
versioned migration graph, a repository reader, or the C# migration root
limit. Optional input records, nested lists, collection-valued results
and partially observed extents remain outside this profile. Stored entity
fields stay scalar.

Rebuild deployments for `postgres-serial/8`. Existing `seedFrom` source
still works. The deployment digest now covers path segments, catalog
layouts, predicates, selections and fallbacks. Changing the projection
does not migrate installed rows.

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
- [PostgreSQL mapping](../../src/adapters/Cohesive.Adapters.Postgres/PostgresEntityRepositoryMappingBuilder.cs)
  supports `PartitionByIdentity` for a globally keyed table. This host keeps
  identity unique inside its single pinned logical scope. The
  [Cosmos tests](../../src/Cohesive.Tests/Cosmos/CosmosFixedPlacementTests.cs)
  distinguish dynamic routes from evidence of fixed placement. The
  [commit tests](../../src/Cohesive.Tests/Storage/Conformance/EntityTransitionCommitProtocolTests.cs)
  inform conditional conflict, lost response and exact replay checks.
- [Aspire First](../../eng/examples/aspire-first/PostgresCosmosWorker/PostgresCosmosStorage.cs)
  puts orders and reservations in PostgreSQL. Its
  [Cosmos binding](../../src/adapters/Cohesive.Adapters.Cosmos/CosmosEntityStorageBinding.cs)
  validates the native partition path and uses bounded acquisition. Its limits
  cover enumeration, keys, chunks and pages. The Rust emulator profile uses
  one conditional item per inventory partition, with row and byte limits.
  It has no native multi-item batch,
  remote creation or remote serialized commands.
  Local emulator checks cannot establish live Azure guarantees.
