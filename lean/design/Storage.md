# Storage routing in Lean

A reservation has an ID and a SKU. To place a new reservation by SKU, a
writer can read the SKU from the row. To fetch that row by reservation ID,
the repository would need the row before it knew where to look. Changing
the database cannot supply that missing input.

For splitting, joining and moving versioned extents between stores, see [offline migrations](Migrations.md).
The source keeps write authority throughout candidate verification.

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

## One placement verb

Open `Cohesive.Infra` to use `store` for both subjects.

```lean
def orders := store Purchase (.postgres Benchmark.database)

def output := store published (.projection reporting) {
  table := "available_orders"
  columns := { id := "order_key", units := "count_units" }
}
```

Use entity bindings in `placements` and stored query results in
`materializations`. An entity accepts optional `partitionBy`, `independent`
and `indexes` arguments. The table form requires a materialization. Each
column override selects a field of the result, and omitted fields retain
their logical names. The [checked example](../Tests/Publication.lean)
covers both local and independent databases.

This follows the distinction between C# [entity mappings](../../src/adapters/Cohesive.Adapters.Postgres/PostgresEntityRepositoryMappingBuilder.cs)
and [materialized rows](../../src/adapters/Cohesive.Adapters.Postgres/PostgresMaterializedRows.cs).
Lean shares the spelling while keeping their validated contracts separate.
The table block expands to `ViewStore.bind`. Existing entity applications
remain ordinary Lean calls. The storage IR and deployment profile are unchanged.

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
      (partitionBy := fun item => item.partition)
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
| `fun item => item.partition` on inventory | Logical scope | Logical scope | Supported |
| `.fixed "local"` | Literal after scope check | Same literal | Only when equal to application scope |
| `fun item => item.sku` on inventory | SKU | Entity ID | Supported |
| `fun item => item.sku` on reservation | SKU | Missing | `pointNeedsField ["sku"]` |
| `fun r => { scope := r.partition, id := r.id }` on reservation | Both components | Scope and ID | Supported |

Only required text fields can be selected. Paths preserve segment boundaries.
A partition record labels its components for readers. The labels must be
distinct and are erased during lowering. The physical route uses the components
in source order. For example, `fun r => { kind := "line", id := r.id }` puts
the fixed text before the ID. Swapping the fields changes the route.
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

def bySku := Benchmark.partitioned "fulfillment/by-sku" (fun item => item.sku)
def byScopeSku := Benchmark.partitioned "fulfillment/by-scope-sku"
  (fun item => { scope := item.partition, sku := item.sku })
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

The `postgres-serial/15` deployment carries the ordered components on each
explicit placement. A default coordinator scope route can be omitted.
The [generated codec](../Codegen/Codecs.lean) projects the same closed
component type and arity limit into Rust. The [host](../../rust/src/plan/realization.rs)
checks arity, literals, exact subjects, authority and consent before connecting.
A changed authority or primary route invalidates the storage pin. Rebuild older deployments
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

## Secondary equality indexes

Declare mandatory access paths on the storage binding. The
[remainder deployment](../Examples/Remainder.lean) keeps the default
scope route and indexes the reservation's order reference.

```lean
placements := [
  store Reservation (.postgres Benchmark.database)
    (indexes := [fun r => r.orderId])
]
```

Each entry requests one non-unique equality index. Two paths request two
independent indexes. Lean checks the owner contract, path type and direct
field, rejects duplicates and primary selectors, and sorts by field name.
`Deployment.storagePlan` exposes the decision. Unindexed deployments keep
their existing encoding. The optional `indexes` placement field is covered
by the deployment fingerprint. Hosts unaware of this field reject the
placement. The program digest, logical identity, partition and stored
address pin stay unchanged when only secondary paths change.

The infrastructure compiler rejects a Cosmos request until its adapter
can provide and qualify an equivalent access path. PostgreSQL installs a
partial hash index per root and field, using exact C-collated equality on
the JSONB text value. Hash keys avoid imposing a B-tree entry size limit
on arbitrary text. PostgreSQL rechecks collisions. The adapter derives a
stable name from the root and field, independent of declaration order.

The C# [entity schema](../../src/adapters/Cohesive.Adapters.Postgres/PostgresEntitySchema.cs)
binds direct mapped columns and supports ordered covering payloads.
The JSONB profile supports equality alone. It shares the C# requirement to
[check the live definition](../../src/Cohesive.Tests/Postgres/PostgresEntitySchemaTests.cs)
including method, predicate, expression, collation, operator class and
validity. No name-only acceptance, uniqueness, range or covering promise
is implied. The check establishes availability. PostgreSQL chooses each
physical plan using its own statistics.

### Review missing indexes before deployment

With the databases feature, run either CLI on a verified deployment file.
This needs no resource URLs, PostgreSQL instance or setup permission.

```sh
cohesive-runtime recommend-indexes baseline.cohesive
cohesive-runtime recommend-indexes baseline.cohesive observations.json
```

Try removing the `indexes` argument from the remainder example and
recompiling it. The first command reports one candidate for
`example/reservation@4.orderId` on `primary`. Its `textEqualityQueries`
point to the Lean declarations of `orders/balance@1` and
`orders/candidates@1`. An order ID lookup already uses the primary key.
Restore the argument and rebuild to get an empty recommendation list.
Only the declaration changes the deployment. Use `inspect-infra` to
detect a missing physical index even when that list is empty.

[Lean](../Cohesive/IndexAdvice.lean) defines the report and measurement
contracts. The [PostgreSQL compiler](../../rust/src/host/postgres/deployment/advice.rs)
groups the [prepared acquisition predicates](../../rust/src/host/postgres/catalog.rs)
by exact owner and field. Each must pass storage admission for a direct
secondary text field. The same correlated equality proof drives execution.
Each input of a local left join can retain its own leading equality filter.
For example, `fulfillment/details` looks up reservations by order ID even
when it scans all inventory. The join condition alone supplies no index
candidate. Moving inventory to Cosmos makes this a mixed-authority snapshot,
so only independent local queries can still justify the reservation index.
Scope fields and declared paths are excluded.
An argument containing NUL falls back to a snapshot at execution time.
The report covers linked queries regardless of invocation frequency.
PostgreSQL may still choose a sequential scan.

The C# [query compiler](../../src/adapters/Cohesive.Adapters.Postgres/PostgresRelationQueryCompiler.cs)
consults declared paths for inverse relationship equality. Its
[explain projection](../../src/adapters/Cohesive.Adapters.Postgres/PostgresRelationQueryExplainProjector.cs)
retains compilation provenance. Here the JSONB adapter can also suggest an
undeclared path because it already emits an index-compatible predicate.
[Ordered page advice](#reading-the-index-advice) belongs to the normalized
SQL table planner. Cosmos container policies and SQLite outbox indexes
remain outside both profiles.

#### Optional paired measurements

The second invocation accepts a JSON array with at most one observation
per candidate. Copy `deployment`, `resource`, `subject` and `field` from
the baseline report. The following example only applies to the pinned
[12,801-order benchmark](https://github.com/cohesivesystems/cohesive-evals/blob/2110928d287215a09cd24809f10b1bad0449c1ca/benchmarks/order-fulfillment/tasks/remainder/matched/INDEXES.md).

```json
[{
  "deployment": "fafdadf5ea3e3c369dfc56a183020933b563ee38637cee96dd3ca2a62b847935",
  "resource": "primary",
  "subject": {"id": "example/reservation", "revision": 4},
  "field": "orderId",
  "evidence": "cohesive-evals@2110928d/indexes/12801",
  "baseline": {"lookupMicros": 21837741, "writeMicros": 708197, "storageBytes": 0},
  "indexed": {"lookupMicros": 5716568, "writeMicros": 777416, "storageBytes": 630784}
}]
```

Use equal workloads with just that index changed. Count each mixed
operation once, even if it calls several affected queries. Here each arm
sums the elapsed times of four timed HTTP phases across six launches
and separately sums six fixture insertion times. Storage is the median
secondary index size after loading. The estimate subtracts 69,219 µs
of extra insertion time from 16,121,173 µs of HTTP savings. The result
is 16,051,954 µs saved across those phases with 616 KiB of extra storage.
This excludes index creation, warmup and insertion commit time.

Durations and byte counts are unsigned 64-bit integers. Signed 64-bit
differences preserve regressions. Duplicate, stale, unrelated or
out-of-range evidence fails the advisory command. The operator owns
measurement quality and comparability. Without a matching observation
the candidate has no estimate. Never add estimates for overlapping
workloads or treat a historical result as a deployment guarantee.

### Installation

Fresh `seed` installs and checks indexes in the local initialization
transaction. For an existing matching store stop writers, set the usual
resource environment variables and run the following offline.

```sh
COHESIVE_SETUP=1 cohesive-runtime prepare-indexes indexed.cohesive
cohesive-runtime inspect-infra indexed.cohesive
```

Setup locks the entity table against writers and builds missing indexes
in one transaction under the host statement timeout. A pin mismatch,
wrong existing index or failed check aborts the batch. Setup never
drops, rebuilds or renames an operator's object. Removing a declaration
leaves the physical index in place. Startup and inspection perform no
DDL. The inspection report lists each expected physical name, root,
field and validity. Drift blocks serving. Schema management must remain
exclusive while a host is running. Large online builds and index retirement
remain separate operator tasks.

The generic catalog reader emits the same escaped schema constants for
the field and root as the index, so a generic prepared plan can prove the
partial predicate. Request values stay bound. This adds no new logical
pushdown rules. A query that still requires full acquisition cannot
benefit from the equality index.

## Import projections

Use [`dataImport`](../Cohesive/Syntax/DataImport.lean) to declare the
arrays in one JSON document and how each targeted root is written.
[LocalInfra](../Examples/Shared/LocalInfra.lean) assigns this value to
`imports`. The [fulfillment walkthrough](../../rust/examples/fulfillment/README.md#declare-the-import)
also shows a nested path and a lookup.

- Each entry in `sources` names one required array and its row shape.
  The names are exact JSON keys. Declare each once. Every array must
  supply a root or appear in a lookup.
- `seed Order from sales` requires the exact `importShape Order`.
  This is the entity shape without the trusted partition field.
  Use `seed Order from sales as s { … }` to assign fields explicitly
  in entity order. The same projection rules apply to `insert` and
  `upsert`. Each target has one source and each array can directly
  supply at most one target.
- A lookup sees its source row and a local match alias. The fallback
  sees only the source. Reusing a relation in several fields produces
  one catalog entry. Only referenced arrays enter the projection's catalog,
  in source declaration order. Writes are linked in application root order.

The C# [seed service](../../src/Cohesive.Storage/Seeding/GenericRepositorySeedDataService.cs)
checks registered sources by name. The [mapping builder](../../src/Cohesive.Relations/Migrations/SchemaMapping.cs)
checks ownership of typed paths. Here Lean resolves aliases and checks
source names during elaboration, before linking the entity contracts.
JSON keys are case sensitive, unlike the C# source registry. This profile
has no source callbacks or skip-existing policy. Whole-row
writes bypass transitions, events and command receipts. Use `invoke` when
the application must decide whether a change is allowed.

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

### Write policies

| Declaration | Store | Existing identity | Missing identity |
| --- | --- | --- | --- |
| `seed` | Fresh | Refuse another initialization | Create |
| `insert` | Installed | Reject the document | Create |
| `upsert` | Installed | Replace all projected state | Create |
| `invoke` | Installed | Run a present-subject command | Requires a create-if-absent command |

A seed must cover every root. An installed-store document can combine
inserts and upserts for a subset of roots. The compiler rejects mixing
these operations with seed. Duplicate identities in whole-row writes fail. Unmentioned entities and rows remain unchanged.

[Delivery](../Examples/Import.lean) updates inventory and creates reservations
against the installed fulfillment application. The deployment fingerprint
includes each write policy. An operator must explicitly run the
[import command](../../rust/examples/fulfillment/README.md#write-to-an-installed-store)
to apply a document. A changed import alone does not invalidate the
storage pin or run during startup.

The [PostgreSQL interpreter](../../rust/src/host/postgres/import.rs)
projects the whole document before taking locks. It acquires the usual
serialized subject locks in sorted address order, then locks the deployment
and takes a `SHARE ROW EXCLUSIVE` lock on the entity table. This is a
maintenance operation. Ordinary reads continue, while other entity writers
wait, including writers of unrelated rows. The transaction checks the
installation, writes each nonempty root with one set-based statement per
[transaction unit](Transactions.md#installed-store-imports), then checks
references before commit. A late conflict rolls back the current unit.
Replacement preserves the row ordinal and increments the version only
if the body changes. PostgreSQL identity sequences can have gaps.

The C# [PostgreSQL repository](../../src/adapters/Cohesive.Adapters.Postgres/PostgresEntityRepository.cs)
distinguishes create-only and replacement and checks batch atomicity.
Its [conformance suite](../../src/Cohesive.Tests/Storage/Conformance/EntityRepositoryConformance.cs)
covers stale versions, partial batches and atomic rollback. This profile
uses one PostgreSQL transaction per unit and offers unconditional
replacement without caller-supplied version tokens. The C#
[Cosmos repository](../../src/adapters/Cohesive.Adapters.Cosmos/CosmosEntityOutboxRepository.cs)
can replace a document conditionally. The Rust Cosmos profile has immutable
seed membership and independent publication. Lean and Rust reject installed
imports on mixed deployments. Seed retains its separate provisioning limits.

### Transition imports

[Stock requests](../Examples/Invoke.lean) projects each line into the
`takeStock` command. The key and occurrence must select required text
fields of the source. The projection can use the same arithmetic, nested
paths and relational lookups as a whole-row write. It supplies all command
fields, in declaration order. The operator supplies the deployment and the
trusted scope. The input cannot choose an operation or a partition.

Lean compares the command definition and initializer against its owning
entity module before emitting the exact target. Rust checks the root,
operation revision, selectors and projected field types before connecting.
The existing deployment profile can still read whole-row mappings. Hosts
without the new variant reject `invoke`.

Use a separate invocation document, with at most one transition mapping
per entity. The host validates all inputs before starting the first transaction.
It acquires the same gates and maintenance locks as installed row writes,
then runs commands in application root order and source array order.
Multiple requests can address one subject. Each sees previous writes in
the transaction. The command owns subject existence, domain guards,
invariants and reference behavior. Imported commands have the same
semantics as direct commands, including creation via a registered
initializer. They do not run the whole-row reference preflight.

Each occurrence ID must be stable and unique across imports in this store.
Use a durable source ID, distinct for each intended change. Duplicates
within a document fail. An already committed occurrence replays only for
the same root, key, operation and normalized payload. The store pin fixes
the application revision and partition. Workflow, direct, initializer and
import receipts use disjoint step numbers. A retry can include old and new
occurrences. Idempotency applies to individual commands, not the file.

A missing subject, rejected decision, conflicting occurrence or database
failure before commit aborts the unit's new writes and receipts. Earlier
units stay committed. A rejected document can be corrected and retried. After an uncertain commit, resend
the original occurrences. Successful receipts preserve the decision,
including events. The importer does not dispatch events or initiate
external requests. This is a trusted offline operation gated by
`COHESIVE_SETUP=1`, without per-row user authorization.

The C# [direct executor](../../src/Cohesive.Storage/DirectTransitionExecutor.cs)
and [receipt tests](../../src/Cohesive.Tests/ExecutionKernel/DirectTransitionExecutorTests.cs)
motivate intent checks and replay after later changes. Direct execution
can retain a rejection independently. The default import scope rolls back the entire
document on rejection. The C# [staged importer proposal](https://github.com/cohesivesystems/cohesive/pull/1019)
uses a cursor and a bounded atomic process per staged row. Here
[transaction scopes](Transactions.md) apply to a document, a row, a
bounded batch or one target partition. There is no cursor, background
worker or pause/resume protocol.

### Relational imports

`seedWith` takes a [MultiEnrichment](../Cohesive/Relations/MultiEnrichment.lean).
The source and every catalog entry describe **raw arrays in one document**.
A catalog may use another root's source, the same root's source or a
supplemental array that creates no entities. Declare the same ordered shape
and enum contracts wherever a name recurs. Each targeted root still needs its own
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
  must resolve to another projected address or, for an installed-store
  write, to an existing address on the admitted route. An installed row
  can satisfy a reference but never supplies an implicit lookup match.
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

Rebuild deployment artifacts for `postgres-serial/15` so each mapping
carries an explicit write mode. Existing `seedFrom` and `seedWith`
declarations remain seed operations.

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

## Import an immutable batch

[History](../Examples/History.lean) adds one [backfill](../Cohesive/Backfill.lean)
to an existing deployment. Use this profile when the coordinator already
holds the complete input. Use `dataImport` for caller-supplied documents.
The existing query table bindings supply the physical destination names.
Only `appendTo` grants the import permission to insert. The compiler checks
each projection against all stored fields of the exact catalog revision,
excluding synthetic identity and scope. Controls reserve three route
templates and reject overlap with application routes.

* PUT `/picking-imports/{id}` with `{"rowsPerSecond":16}` starts a job
  or changes its rate without moving its cursor or resuming a paused job.
* POST to its `/pause` or `/resume` suffix with an empty body. Completion
  is terminal. A pause waits behind an in-flight commit on the same job.
* GET the same job to read batchId, state, imported, total and rowsPerSecond.
  Unknown jobs and empty batches return 404. Rates must be integers between
  one and the declared maximum. These operator routes require trusted access.
  The revision header pins the deployment, including its control contract.

Fresh initialization installs the [checkpoint table](../../rust/src/host/postgres/backfill.sql).
For an existing deployment stop the writers, install that schema and apply
an explicit offline storage pin migration. Never reinterpret existing job
cursors under a different mapping. Provision the public source and outputs
separately. The input has a text batch key and a signed integer ordinal as
its composite primary key. Ordinals may have gaps. The source must remain
immutable, with unique destination keys disjoint from live rows. The
adapter checks logged tables, primary keys and required text, int4 and bool
columns at startup. It assumes stable trusted DDL, no data-transforming
triggers and a dedicated scope. Grant SELECT on the source and INSERT on
the outputs. The coordinator requires synchronous commits and fsync.

The [worker](../../rust/src/host/postgres/backfill.rs) follows the
[C# repair](https://github.com/cohesivesystems/cohesive-evals/blob/e7f8ae31/benchmarks/order-fulfillment/tasks/historical/repairs/HistoryImport.cs).
Each statement locks one due job with SKIP LOCKED and commits every projection,
the largest imported ordinal, count and next due time together. A short insert
aborts the statement. The next attempt always reads committed progress, including
after an uncertain acknowledgement. This construction covers one PostgreSQL
authority and no external effects. The worker caps a claim at two inputs,
charges actual rows and accumulates no credit while offline. The requested rate
is a ceiling with a small burst, not a throughput guarantee. Persistent errors
retry after 500 ms and can delay other batches. Pause the offending job before
repair. There is no cancellation or dead-letter policy in this profile.

### Repeated correlated reads

The [C# interpreter](../../src/Cohesive.Relations/Execution/RelationQueryInMemoryInterpreter.cs)
indexes an eligible leading join equality and tests the full predicate on
the resulting candidates. Its [scan comparison](../../src/Cohesive.Relations.Tests/RelationQueryInMemoryInterpreterTests.cs)
checks reversed operands, duplicate matches and row order.

The [Rust evaluator](../../rust/src/plan/query/eval.rs) applies the same
rule to correlated filters on a direct scan. It scans on the first visit.
On a repeat within the same snapshot it indexes up to two consecutive
leading equalities between scalar columns and argument slots. For example,
`stock.location == location && stock.sku == sku` lets the evaluator visit
only that SKU's rows at the location. The index borrows values from the
snapshot and preserves source order and duplicates. Every candidate still
runs the complete predicate.

An intervening computation ends the usable prefix. Looking past a checked
addition to a more selective equality could hide an overflow. Source
acquisition and change routing still use just the first equality. This
optimization leaves the database read set and publication triggers intact.
The work budget charges the original scan, index construction, each probe
and every candidate. Large matching buckets can still exhaust it.

## Materialize a relation per key

A [keyed materialization](../Cohesive/Relations/Keyed.lean) gives a query result
its own identity and revision. For each argument record in the current partition,
replace the complete previous value. An empty array clears a retired key.
The [picking example](../Examples/Cutover.lean) defines two different results
over the same eligibility rule.

```lean
def eligibleByLocation := CatalogQuery.mk "warehouse/eligible" 1 location% eligible
def allEligible := KeyedMaterialization.rows "warehouse/all-eligible" 1 eligibleByLocation
def page := orderedView pickList fun root => {
  from p in root.picks
  orderBy p.priority desc p.orderId asc
  take 50
  select { orderId := p.orderId, priority := p.priority }
}

def ranked := KeyedMaterialization.ordered "warehouse/ranked" 1 page
```

- `rows` keeps every result row, including duplicates. It makes no new
  ordering promise. Exceeding a row or byte budget fails the replacement.
- `ordered` uses the query captured by an `OrderedView`. In
  [Picking.page](../Examples/Picking.lean), descending priority and ascending
  order ID decide which 50 entries survive. The prefix is part of this result.
  An ordered projection requires one root, so the query creates a root even
  for an unknown location. Missing roots and oversized results fail.
- Both use the shared limit defaults and count compact web JSON bytes before
  publication. Only successful results can advance the checkpoint.

For an independent snapshot adapter, `Cohesive.Infra.exportKeyed ranked`
emits `cohesive/keyed-materialization@1` with the exact query document, result
policy and scale settings. There is no application, endpoint or storage address
in this artifact. The [CLI example](../Examples/Keyed.lean) builds with
`cohesive keyed Examples/Keyed.lean /tmp/open-lines.cohesive` from `lean/`
using the databases feature. The adapter supplies its own capability evidence
to [KeyedEvaluator::bind](../../rust/src/host/pages.rs). It must provide a
complete scoped snapshot within 20,000 rows, including unused sources.

For PostgreSQL publication, register the catalog query in the application and
choose how to enumerate keys and where to publish in infrastructure.

```lean
pagePublication? := some (publishKeyed allEligible Assignment (fun a => a.location)
  "search" "warehouse-eligible")
incrementalPages? := some {}
```

[Picking.worker](../Examples/Cutover.lean) has no API routes. Initialize a fresh
installation with the writer tables present, then call
`Arc<PostgresApplication>::start_keyed` on the connected host. It verifies
storage and starts or resumes the worker without opening an HTTP listener.
Keep the host alive. For a served projection, `Picking.served` supplies
`(serve := some "picks")` and `(control := some "/warehouse-publications")`.
An optional GET must match the query, ordered projection, prefix and budgets.
The control route defers initial activation until an operator requests it.
The operator route and the GET are independent. Existing `publishPages` and
`exportPage` artifacts resolve their route once at admission.

### Typed keys and multiple publications

The query parameter record is the key schema. Its fields can be text, signed
integers, Booleans or declared enums. The partition comes separately from the
deployment. In [Picking.workers](../Examples/Cutover.lean), location and priority
identify a bucket of orders. Several assignments may have the same key.

```lean
def byRank := relation db fun p : (shape { site : text, rank : integer }) => {
  from a in Assignment where a.location == p.site && a.priority == p.rank
  select { orderId := a.order_id }
}

def atSite := CatalogQuery.mk "warehouse/at-site" 1 location% byRank
def siteOrders := KeyedMaterialization.rows "warehouse/site-orders" 1 atSite

def perSite := publishKeyed siteOrders Assignment
  (fun a => { rank := a.priority, site := a.location })
  "search" "warehouse-site-orders"
```

These examples use `open Cohesive.Infra Cohesive.Portable` and
`open scoped Cohesive.ExpressionSyntax` for the selectors. The record form
of `publishKeyed` lowers to `publishBy` with a typed projection. Use
`publishBy` directly to supply an existing reusable projection.

The key projection supplies one stored column per parameter. The compiler
matches labels by name and puts fields in query declaration order. It rejects
omitted, extra or mistyped fields, implicit partition or synthetic identity
fields, nested navigation and scaled columns. This is the enumeration domain.
The query still defines which rows belong to a result.

Register the query definitions once in the application. Use the following
infrastructure field for one or more independently maintained results.

```lean
keyedPublications? := some [
  perSite, perPriority,
  publishKeyed allEligible Assignment (fun a => a.location) "search" "warehouse-eligible"]
```

The compiler sorts publications by logical ID and checks distinct IDs, aliases,
controls and readers. Several publications can share a connection. The [current host limit](../Cohesive/Deployment.lean)
is 32 publications per coordinator to bound dedicated PostgreSQL sessions and
workers. Each publication owns a generation, advisory lock, retained keys,
epoch, checkpoint and key budget. A slow publication can fall behind while
the others advance. There is no atomic cutover across aliases. A shared
source write can still contend with the final checkpoint fences.

[PostgreSQL capture](../../rust/src/host/postgres/keyed.sql) enrolls baseline
and new keys with one projection. Retained old keys allow empty replacements
after moves, deletions and truncation. Committed changes to watched tables
invalidate the publication's whole bounded key set. This includes the shared
entity ledger when the catalog uses local entities. The existing selective
single-text profile uses `pagePublication?` and `incrementalPages?`. Mixing
that strategy with `keyedPublications?` fails admission. Selective tuple
invalidation needs a proof covering every key component and both row images.

Each key must fit PostgreSQL's B-tree index entry limit after encoding.
Keep projected columns non-null and enforce their types in the writer schema.
The retained key budget defaults to 64 per publication and can be raised to
1,024. Exceeding it blocks that worker's progress until the deployment is
repaired. Removing a live row does not remove its retained key.

For a record selector, even with one field, Elasticsearch stores the
argument object in `key` and the complete array in `items` by default.
The document ID is the lowercase SHA-256
of the compact JSON object with sorted parameter names, using Rust's JSON
encoding. Names and scalar types remain distinct. A bare text field
such as `fun a => a.location` retains text IDs and can serve an ordered view over a GET. Projected
keys support the worker and snapshot interfaces. There is no composite GET
encoding yet.

### Relation to C# per-input materializations

The [C# definition](../../src/Cohesive.Storage/Materialization/Authoring/PerInputMaterialization.cs)
and [index binding](../../src/Cohesive.Storage/Materialization/Authoring/PerInputIndexBinding.cs)
separate the query, baseline enumeration and destination. C# checks a route
expression for a direct member of its bound parameter. Lean checks the receiver
and field type during elaboration, then checks that each field names a direct
stored column when linking the publication. As in the
[PostgreSQL index](../../src/adapters/Cohesive.Adapters.Postgres/PostgresPerInputIndex.cs)
and [Elasticsearch pages](../../src/adapters/Cohesive.Adapters.Elastic/ElasticPerInputPages.cs),
changes can invalidate both old and new owners. Retained keys permit an
empty replacement after the last member moves. A versioned write may be
retried after a lost acknowledgement. The checkpoint fence still applies.

C# allows generic input and result types. Its PostgreSQL adapter currently
expects a text key and isolates control state in a schema per target. The
Rust worker uses rows scoped by the pinned publication order, checks the
retained owners and validates trigger arguments before restart. The Elasticsearch
adapter stores an array per key and restricts ordered views to bounded, flat
arrays. The key enrollment limit includes retired keys. The deployment pin
still covers the program and physical binding, including optional routes.
Changing the serving configuration can therefore require a new installation
even when the standalone computation is unchanged.

## Read a ranked page from live tables

[Picking](../Examples/Picking.lean) extends a deployment with one query, a GET
view and three read-only bindings. Bindings name existing tables in the
coordinator's `public` schema. For example, `readTable Stock "picking_stock"
[fun stock => stock.location, fun stock => stock.sku]` derives the synthetic ID from a JSON tuple.
The stored text columns must form a unique, non-null key. The tables must
be dedicated to the deployment's single logical scope. Grant the host access
only to trusted sources. The binding neither provisions the writer's schema
nor filters a shared table by tenant.

Declare each external schema once. Put it in the query catalog and bind
it with `readTable` under `Infrastructure.readTables?`. Only the service's
own mutable roots need entity modules and seed imports. Register the
resulting `CatalogQuery` in `Application.queries`.

Run `#eval IO.ofExcept deployment.checkLinks` before exporting. Lean checks
every catalog entry of every registered query, including private queries.
Each source must match a resolved entity root or a read table by ID and
revision. For example, the order ledger supplies `Purchase` while three
external tables supply `Assignment`, `Line` and `Stock`. Omitting the stock
table reports the query location, `warehouse/pick-list@1` and the missing
`warehouse/stock` revision. An entity reference alone supplies no storage.
The linker checks the full schema and key selectors. The Rust host repeats
the storage check when loading the artifact. Physical table and column
checks still require a live connection.

These excerpts from [Picking](../Examples/Picking.lean) show the three
steps. Group quantities before checking stock so two lines for one SKU
consume their combined demand. Apply the top-50 cutoff after eligibility.

```lean
def db := catalog [Assignment, Purchase, Line, Stock]

def tables := [
  readTable Assignment "picking_assignment" [fun a => a.order_id],
  readTable Line "picking_line" [fun line => line.id],
  readTable Stock "picking_stock" [fun s => s.location, fun s => s.sku]]

def demand := relation db fun p : Ticket => {
  from l in Line where l.order_id == p.orderId
  groupBy { sku := l.sku } into g
  aggregate { sku := g.sku, quantity := sum(l.quantity) }
}

-- The full example correlates demand, stock and order state in pickList.
def page := orderedView pickList fun root => {
  from p in root.picks
  orderBy p.priority desc p.orderId asc
  take 50
  select { orderId := p.orderId, priority := p.priority }
}
```

Use [the Lean snapshot checks](../Examples/Proofs/Picking.lean) while editing.
They exercise the inner relation and deployment links. The [live HTTP test](../../rust/examples/fulfillment/remainder.py)
also exercises the view and the database read budget.

The [PostgreSQL adapter](../../rust/src/plan/query/tables.rs) quotes direct
column names and selects the ledger and all required tables in one statement.
Each invocation sees a single committed snapshot. The table key determines
source order. Duplicate keys and malformed rows fail the read. The current
profile accepts at most 50 stored columns per table, 20,000 total input rows
and the query evaluator's one million work units. These are separate from
the output page size. A mixed Cosmos and external-table snapshot is rejected.
An older reader rejects unknown fields. Deploy the matching host before
enabling read tables and migrate the storage pin explicitly.

The query groups lines by SKU before comparing stock. Every group must
be covered, the sum must match the packed order and a hold must allow the
whole ticket. A global aggregate provides one result even when no assignment
matches. The view sorts eligible occurrences by descending integer priority,
then ascending UTF-16 ordinal order ID. A stable sort preserves equal keys.
`take? := some 50` selects a prefix before the response budget is charged.
A plain response limit alone still rejects oversized responses.

For a catalog with external tables and one text parameter, the adapter
can restrict each source before transfer. It follows leading equalities
through direct projections and correlated bindings. In this example,
location selects assignments and stock. The assignments' unique order IDs
select order documents and lines. A materialized CTE shares the filtered
assignments within one statement. Native equality admits index candidates
and ordinal equality checks exact text, including on insensitive collations.
This works for ordinary reads and publication alike.

Every occurrence of each source must prove a compatible restriction.
An unconstrained scan, a computed lookup key or a composite owner key
needed for correlation keeps the bounded full snapshot. The cap counts
all acquired candidates before ranking. It never licenses returning a
partial answer. PostgreSQL may still scan many more rows. Index
the location and lookup columns, keep table statistics current after bulk
loads and inspect the executed plan, especially for externally defined views.

The Rust evaluator still executes the query and sort. The C# [physical executor](../../src/Cohesive.Relations/Acquisition/RelationQueryPhysicalExecutor.cs)
can deduplicate and batch relationship keys across multiple sources.
The single-authority adapter here uses one SQL statement. The C# [ranked compiler](../../src/adapters/Cohesive.Adapters.Postgres/PostgresRelationQueryCompiler.RankedCandidates.cs)
and [tests](../../src/Cohesive.Tests/Postgres/PostgresRankedCandidateTests.cs)
show when candidate pruning can preserve multiplicity, missing groups and
aggregates. The [SQLite compiler](../../src/adapters/Cohesive.Adapters.SQLite/SqliteRelationQueryCompiler.cs)
also checks ordering evidence. Pushing a limit below eligibility, or using
UTF-8 byte order for a UTF-16 tie at the cutoff, can change the page.
No native top-k, secondary index recommendation for these scans, or incremental
maintenance is implied.

## Map one finite snapshot

[Rooted.Mapping](../Cohesive/Relations/Rooted.lean) names an input bag, typed
scalar references and independent children. Each uses the shared projection
syntax. A lookup checks every supplied ID. Null is allowed only on a declared
nullable edge and yields null output fields. A required null or dangling
reference yields the first missing relation in root and declaration order
with no partial rows. An omitted field is malformed. A downstream mapping
can consume a subset of row fields. Inputs use flat text, integer and boolean
columns and nullable text. Unknown input bags, duplicate identities and
malformed values fail before projection.

The [host](../../rust/src/plan/rooted.rs) indexes each lookup once per
snapshot, groups children by owner and emits roots in input order. Child
identity is owner-local. Each collection uses signed sequence followed by
ordinal ID, with an empty array for no matches. Orphans do not contribute
rows. These rules follow the C# [rooted view](../../src/Cohesive.Relations/rooted-view.md).
The snapshot lives in memory for one request. Persistent maintenance would
also have to invalidate both owners on a move and publish changes and
checkpoints atomically. There is no durable materialization in this profile.

Run the [fixture](../Tests/Rooted.lean) from the Lean directory with the
Rust binaries on PATH.

```sh
cohesive mapping Tests/Rooted.lean /tmp/rooted.cohesive
echo '{"roots":[{"id":"a","ref":null}],"links":[],"children":[]}' |
  cohesive-runtime mapping /tmp/rooted.cohesive
```

The expected response is `{"rows":[{"key":"a","label":null,"items":[]}]}`.
The CLI stops on a malformed snapshot. A missing relation is a successful
evaluation with a `missing` outcome and the next line can still run.

## Publish a rooted projection in PostgreSQL

For new keyed projections, start with a [typed relation](Relational.md#first-implementation).
Use `search.mapping "load/search" 1 location%` to specialize the projection
and `search.postgres (path% stops) "ops" "stops"` to bind a source. The same
execution profile remains available to existing explicit mappings.

Use the same [mapping](../Cohesive/Relations/Rooted.lean) for published
documents. Bind the root and each direct collection once. For example, given
the inputs in [Tests/Rooted.lean](../Tests/Rooted.lean), an entry point
for the projection without the optional lookup would be

```lean
def documents := { mappingSpec with lookups := [] }

def main : IO Unit :=
  documents.exportBackfill [
    roots.postgres "ops" "roots",
    items.postgres "ops" "items" [("fk", "parent")]
  ] (maxRoots := 50) (sourceRows := 100)
```

A deployment supplies the resource URL through `COHESIVE_RESOURCE_ops`.
Run from the Lean workspace with database-enabled binaries on PATH.

```sh
cohesive mapping-backfill Documents.lean documents.cohesive
cohesive-runtime mapping-backfill documents.cohesive explain
cohesive-runtime mapping-backfill documents.cohesive init
cohesive-runtime mapping-backfill documents.cohesive build search 2
cohesive-runtime mapping-backfill documents.cohesive get search A
```

The view name selects an instance. The exact artifact digest isolates its
generations. Before publication, reads fail. After publication, a missing key
returns JSON null, including after an empty build. A read needs only the two
generation and document tables installed by `init`. Reserve the
`public.cohesive_paged_*` names for this adapter in a trusted database.

The [plan](../../rust/src/plan/rooted/backfill.rs) requires a logged public
root table with an immediate, single text primary key. Use nonempty IDs.
The first page starts at the beginning. Later pages seek strictly past the
last committed identity under PostgreSQL C collation. Index the root key and
each child owner under that collation. Use at most 50 logical fields per
source for the PostgreSQL JSON object constructor. Each nonempty page
fetches each collection for exactly its owners with a separate limit of
`sourceRows + 1`. An extra row fails the entire page. The shared mapping
evaluator validates rows and orders each collection independently. Budgets
bound row counts, not bytes or the cost of a single document.

### Batching and concurrent reads

Set the provider limit on the physical backfill. The default is one.
For example, the twelve-input Load Search placement can use

```lean
plan.exportBackfill tables (maxRoots := 100) (sourceRows := 100)
  (mongo := directories) (dependencies := .indexed .reliableBothImages)
  (concurrentReads := 4)
```

The limit is a positive 32-bit count per page. PostgreSQL consumes one
slot for all ready tables. Each independent MongoDB collection read takes
one slot. Resource setup, root selection, publication and the next page
remain outside this overlap. The delivery assumption in this example
belongs to the indexed strategy. Batching works with all reverse strategies.

The [planner](../../rust/src/plan/rooted/backfill.rs) schedules each
input only after its referring rows are available. Use `explain` to see
`concurrentReads` and the ordered `rounds`. These replace the old linear
`order`, `children` and `postgresLookups` fields. Each round lists the
PostgreSQL inputs in slot order, the prepared SQL and the indexes into
`mongodb`. For Load Search the first round reads four child collections
and three direct lookups together. The second can read equipment types
alongside Facility, Profile and Preferences. Each MongoDB request still
uses one keyed find. Dependent rounds wait for successful predecessors.

The [runtime](../../rust/src/host/postgres/rooted/acquisition.rs) follows
the ready-provider rule in [RootedPage](../../src/Cohesive.Relations/Authoring/RootedPage.cs).
[PostgresRootedTables](../../src/adapters/Cohesive.Adapters.Postgres/PostgresRootedTables.cs)
uses an Npgsql batch of separate commands. SQLx receives one tagged
`UNION ALL` statement per nonempty PostgreSQL round, on the transaction
holding the generation lock. A branch with no keys binds a zero limit.
Other branches each probe one row beyond their own budget. Tags keep
interleaved rows separate. The branches share a statement snapshot, while
successive rounds may observe different commits. MongoDB reads remain
independent. There is no distributed snapshot.

Within a round the host joins bounded groups of readers. A failed group
finishes its admitted siblings and reports the SQL error first, then
external failures in plan order. No later group starts after an error.
A failed page rolls back together with its cursor. A failed incremental
delivery rolls back every affected page. Grouping can increase peak memory
and database pressure. Choose the bound for the deployed providers.

The [store](../../rust/src/host/postgres/rooted.rs) locks the pending
generation before reading its cursor and commits each page with its
documents. Retry the build on stable inputs to resume, optionally reducing
the root count. An empty scan promotes the candidate and deletes the previous
generation atomically. The cascade can make that last transaction proportional
to the old view size. Reissuing a completed build starts a fresh generation.

### Keep a worker alive across changes

The [C# view](../../src/adapters/Cohesive.Adapters.Postgres/PostgresRootedView.cs)
uses its bound Npgsql connection for each fresh read-committed transaction.
The twelve-input C# binding also keeps one MongoDB client for the fixture.
Use a [BackfillSession](../../rust/src/host/postgres/rooted/session.rs)
for the same provider lifetime in Rust.

```rust
let mut worker = plan.session(&resources, &url, "search", 50).await?;
let result = async {
    for change in deliveries {
        worker.apply_change(change).await?;
    }
    Ok::<_, String>(())
}.await;
worker.close().await;
result?;
```

Bind one serial worker per view and resource configuration. The view must
already be published for incremental delivery. Use `worker.rebuild()` for
initial publication, replacement or interrupted build recovery. PostgreSQL
connects lazily. A successful operation retains the connection and its
prepared statements. A failure or cancellation during SQL work discards
the connection. Retry the same delivery explicitly, including after a lost
commit acknowledgement. A worker waiting on stdin holds an idle connection,
so budget one connection per active worker and close it before exiting.

Each delivery reacquires the publication lock, reads the generation, and
checks the root key and pinned indexes. Each operation checks the required
MongoDB collections together per resource, even on a warm client. Keep the
catalog stable during acquisition. No lookup rows or generation decisions
survive between calls. MongoDB clients drain on explicit close. The CLI and
one-shot plan methods use a fresh session per operation. Unlike the C#
caller-owned transaction overload, this API owns the entire transaction
and does not enlist an external checkpoint.

### Inspect and resume an interrupted build

```sh
cohesive-runtime mapping-backfill documents.cohesive status search
cohesive-runtime mapping-backfill documents.cohesive build search 2
```

`status` reads PostgreSQL once without contacting the sources. Its
[Lean contract](../Cohesive/Portable/RuntimeWire.lean) identifies the view
by name and artifact digest. Generation IDs are opaque strings. These
fields are optional and may coexist during replacement.

| Field | Meaning |
| --- | --- |
| `published` | The generation serving reads. Absent before first publication. |
| `pending.generation` | The private build to be resumed. Absent when no build is in progress. |
| `pending.lastRoot` | The last committed root, omitted until the first page commits. |

After a failure, keep the sources and bindings stable. Reissue `build`
with the same name and artifact to resume. The caller never supplies the
cursor. The host locks the private generation and compares the checkpoint
with the greatest staged key using the document primary key. A mismatch
stops the build. This checks the resume boundary only. It cannot detect an
arbitrary missing interior row or an upstream edit.

Each private page scans unique roots strictly after the cursor under
the generation lock. It can insert documents and distinct reverse edges
directly, including edges to missing targets. A duplicate key, a short
write of either set or a failed checkpoint rolls back the entire page.
Live refresh still reconciles the full requested edge set per owner, even
when it is empty or when the projected document did not change.

The final transaction deletes the old generation for this name and revision.
PostgreSQL cascades deletion to documents and their reverse edges before
promotion. Failure during the final switch rolls back both
retirement and promotion. Point reads continue to see the previous complete
generation. If a commit acknowledgement is lost, compare the pending ID
with `published` before retrying. A new `build` after promotion starts a
fresh replacement. A failed `apply` can be retried with the original
images once the store is available. It recomputes current results.

### C# reconciliation

[RootedPage](../../src/Cohesive.Relations/Authoring/RootedPage.cs) and
[PostgresRootedView](../../src/adapters/Cohesive.Adapters.Postgres/PostgresRootedView.cs)
supply the reference for owner batching, overflow detection and visibility.
The generic [rebuild executor](../../src/Cohesive.Storage/Materialization/MaterializationRebuildExecution.cs)
separates reads, hydration, writes and checkpoints. This profile binds one
PostgreSQL resource and commits writes with the checkpoint. It assumes
stable sources across the entire scan and retries. Use a fresh instance
if previously scanned inputs changed during an interrupted build. C# also
coordinates operators with a session lease and drains pending deliveries
at cutover. This profile serializes pages with row locks, keeps revisions
independent and blocks deliveries during a build. It has no replay queue.
A scan that can revisit an owner would need reconciliation or a separate
replay phase. The C# grouped index and current-source lookup strategies
are separate physical choices. Rust retains the ordered reverse index
and can still find prior owners during delayed delivery.

The [impact compiler](../../src/Cohesive.Storage/Materialization/MaterializationImpactPlanCompiler.cs)
also derives inverse routes and history needs. Here the compiler admits
direct owners and optional lookup paths. For a Stop move, both sides of the update are required.
The [Lean reference](../Tests/Nested.lean) and Rust use the mapping's
identity and owner paths, including when physical column names differ.

## Refresh a published rooted projection

After committing a source change, send a single JSON object on stdin (up to
2 MiB). Use logical input and field names. An insert carries `after`, a
delete carries `before` and an update carries both. The producer must supply
complete images. Omitting a previous owner makes a move indistinguishable
from an insert. Use `Rooted.Change.update` in Lean to require both rows.

```json
{"input":"stops",
 "before":{"id":"x","loadId":"Z","sequence":10,"facilityId":"east"},
 "after":{"id":"x","loadId":"Q","sequence":-2,"facilityId":"shared"}}
```

```sh
cohesive-runtime mapping-backfill documents.cohesive affected < move.json
cohesive-runtime mapping-backfill documents.cohesive apply search 1 < move.json
```

For the [nested example](../Tests/Nested.lean), `affected` returns
`["Z","Q"]` offline. Equal keys collapse to one entry. A Load image routes
by its own ID. A Stop routes by its owner even when that owner no longer
exists. Unknown sources and malformed images fail before source acquisition.

`apply` locks the published generation of the exact revision before reading
current PostgreSQL rows at READ COMMITTED. It uses the point query shown as
`byKeys` in `explain`, deletes absent roots and hydrates present roots through
the same bounded acquisition and projection as a rebuild. With size one
the move requires two pages. Both commit together. Failure on the second
page rolls back the first. Acknowledge only after success. Duplicate or
out-of-order deliveries recompute current data, including current optional
lookups. Unchanged documents skip the update.

This is caller-driven delivery. No feed, durable receipt or automatic
retry is installed. Keep sources stable during a rebuild and its retries.
An unpublished or pending generation blocks refresh, so retry after
publication. C# can track changes during a private rebuild. This adapter
does not yet maintain that catch-up history.

### Reverse lookup changes

The same [nested relation](../Tests/Nested.lean) accepts a change to an
optional input. For example, save this as `facility.json` when a previously
missing Facility arrives.

```json
{"input":"facilities","after":{"id":"late","name":"Pier 3"}}
```

```sh
cohesive-runtime mapping-backfill documents.cohesive impact < facility.json
cohesive-runtime mapping-backfill documents.cohesive apply search 2 < facility.json
```

`Rooted.Mapping.impact` and the offline command return
`{"lookup":"facilities","keys":["late"]}`. Without `lookup`, the keys are
already root IDs. The older `affected` command accepts only direct changes.
Only the published generation can resolve a reverse route.

As in [RootedPage](../../src/Cohesive.Relations/Authoring/RootedPage.cs),
each owner contributes one dependency per distinct requested key **before**
the lookup. Repeated visits from one Load count once. Distinct Loads sharing
a Facility retain independent entries even when MongoDB returns no document.
By default, PostgreSQL stores one row per generation, logical input, lookup key and root.
Reconciliation runs alongside document publication, including when a Stop
moves between two absent Facilities and its JSON stays identical. A deleted
document cascades to its dependencies. A generation switch retires both.

The default uses the row strategy from
[PostgresRootedView](../../src/adapters/Cohesive.Adapters.Postgres/PostgresRootedView.cs).
For each distinct before/after key it seeks past the last owner under C
collation and reads up to one page. The ordered union removes duplicate
owners and returns at most one page. Refresh uses the usual root, child and
directory readers. Unused keys require only an index probe after setup.
Page memory is bounded by the root budget and each collection's row budget
times its number of lookup edges. There is no separately configurable
dependency budget. The transaction and
generation lock span the full fan-out. Duration and write volume can grow
with the number of affected roots.

**Upgrade** all writers together. Run `init` before using the new host on
existing storage. It adds the dependency tables and marks old generations
as unindexed. They stay readable. Rebuild lookup-bearing views before
applying changes. Start a fresh instance for a legacy interrupted build.
An older writer cannot maintain these indexes.

### Choosing how to find owners

The dependency policy belongs to PostgreSQL placement. The same relation
and change images work with each policy. For example, using the bindings
in [Carriers.lean](../Tests/Carriers.lean),

```lean
m.exportBackfill [root, target] 3 2
m.exportBackfill [root, target] 3 2 (dependencies := .grouped)
m.exportBackfill [root, target] 3 2
  (dependencies := .indexed .reliableBothImages .grouped)
```

* Omitting the policy preserves the existing artifact and ordered edges.
* `.grouped` stores a sorted array of distinct (input, key) pairs per
  generation and root, with a PostgreSQL GIN index. The pair is JSON
  encoded so arbitrary text keys cannot alias other inputs. Clearing the
  last request stores an empty array. Unchanged arrays skip updates.
  GIN membership may collect and sort many matches before the first page.
  Statistics refresh runs after promotion and can skip a busy table.
* `.indexed .reliableBothImages` allows current-owner queries. The
  optional final argument chooses the fallback, defaulting to `.edges`.
  **Only assert this when every committed source change is delivered
  until acknowledged, including both images of moves.** This is an
  operator assumption. A target change may miss a former owner until its
  own move or deletion arrives. Keep the source bindings stable.

As in [PostgresSourceLookups](../../src/adapters/Cohesive.Adapters.Postgres/PostgresSourceLookups.cs),
a direct reference, a child reference or one local intermediate can
identify owners without reading the final target. A Facility stored in
MongoDB can use the indexed Facility key on PostgreSQL Stops. Traversing
a MongoDB intermediate requires stored requests. Nested projections still
use every intermediate during hydration even if no reverse rows are stored.

Run `mapping-backfill FILE explain` to inspect the policy, candidate SQL
and required leading columns. On build, the adapter checks live, valid,
unconditional PostgreSQL text B-trees with deterministic column collation
and the built-in text operator class. This establishes eligibility.
PostgreSQL chooses the actual execution plan. An unsupported path or
missing index uses the declared fallback for that input. Source and
grouped queries deduplicate owners before limiting the page.

Run `init` after upgrading writers. Run `status NAME` to see
`sourceLookups` for the publication and independently under `pending`
when source candidates exist. An empty list means all paths use storage.
The generation pins this set at creation. New indexes take effect on
a fresh build. A missing pinned index stops resume, promotion and
refresh. Restore it to resume an interrupted build. A fresh replacement
can select a stored strategy while the old generation continues to serve
reads. Changing the Lean policy changes the artifact digest and requires
a separate build. The grouped table coexists with the ordered table,
so no in-place rewrite of legacy dependencies is required.

### Refreshing many owners

[PostgresRootedView.Refresh](../../src/adapters/Cohesive.Adapters.Postgres/PostgresRootedView.cs)
uses a bounded keyset query per page. Its grouped path specializes a
single key and takes the distinct union for two keys. It uses an Npgsql
batch to persist a page. On the previous Rust path the busiest benchmark
rename visited 4,451 owners in pages of 50 and issued 91 separate grouped
membership searches, including the terminal empty result.

The [PostgreSQL worker](../../rust/src/host/postgres/rooted/dependencies.rs)
now opens one forward-only transaction cursor for the grouped route.
One row per generation and root means an overlap test against both
encoded keys selects a shared owner once. The worker binds the generation,
keys and input name. Each `FETCH` uses the admitted page size and checks
strictly increasing identities across pages. The cursor is private to the
delivery transaction and closes on commit or rollback. After an error,
redeliver the change from the beginning.

Only stored group membership uses this snapshot. The generation lock
excludes other writers, and reconciliation touches only owners already
visited. Indexed source routes still use fresh keyset reads at READ
COMMITTED. Ordered edge storage keeps its two bounded seeks. All three
routes read current root rows separately and finish the page before
fetching the next. PostgreSQL may sort the full matching set or spill it
to disk. Only a page of owner IDs crosses the driver boundary at a time.
A small grouped delivery pays for cursor declaration even if no keys match.

Grouped refreshes now write the documents and reconcile membership in
one statement. The two writes target separate tables and use the same
page inputs. A reference can change even when the document stays equal.
Private build pages retain independent row count checks. For indexed
leaves the worker collects distinct read keys without building an owner
list. Intermediate lookups still carry their owners to subsequent rounds,
including a stored fallback downstream of an indexed reference.

### Combine PostgreSQL and MongoDB lookups

Use the same `lookup optional` on the driver and on a collected row.
[Carriers.lean](../Tests/Carriers.lean) declares `carrierId : .nullable .text`
and selects a scalar on the Load.

```lean
CarrierName := lookup optional c in carriers key c.id via l.carrierId select c.name
```

To combine this with the Stop projection above, add the Carrier source to
the input shape, include the nullable result in the document and bind
each source once. Here `visits` still reads Facility through the Stop.

```lean
plan.exportBackfill [
  search.postgres (path% loads) "ops" "loads" [("carrierId", "carrier_id")],
  search.postgres (path% carriers) "ops" "carriers",
  search.postgres (path% stops) "ops" "stops" [("loadId", "load_id"), ("facilityId", "facility_id")]
] (maxRoots := 100) (sourceRows := 100) (mongo := [
  search.mongo (path% facilities) "directory" "facilities" [("id", "_id"), ("name", "Name")]
])
```

The PostgreSQL adapter requests each nonempty set of distinct IDs once
per input per page using `ANY($1)` and a `sourceRows + 1` limit. Use a
unique text key indexed under C collation. The interpreter rejects duplicate
returned IDs and overflow before publishing the page. It does not inspect
unrequested rows. Inspect `rounds` and `mongodb` in the plan.

| Load carrierId | Carrier row | CarrierName | Reverse dependency |
| --- | --- | --- | --- |
| null | irrelevant | null | none |
| "late" | absent | null | carriers / late |
| "shared" | present | selected name | carriers / shared |

Reassigning a Load from a missing Carrier to null removes its old dependency
even when the document is unchanged. A Facility named "shared" has its own
owner set. Both sets commit with the documents. The Rust adapter keeps
persisted dependencies by default. Both runtimes can instead query
eligible indexed sources with the required delivery guarantees. Rebuilds still require stable inputs,
and changes require explicit delivery. This placement provides no
cross-database snapshot.

## Enrich a child collection from MongoDB

[Tests/Nested.lean](../Tests/Nested.lean) binds the Load and Stop tables to
`ops` and the Facility collection to `directory`. A named source has one role
in this profile. The plan checks full coverage, the text key, direct BSON
names and aliases before connecting. MongoDB requires the key to be `_id`.
The source fields must exist with primitive BSON string, bool, int32 or
int64 values of the declared kinds.

```lean
def main : IO Unit := do
  let plan ← IO.ofExcept (search.mapping "load/search" 2 location%)
  plan.exportBackfill [
    search.postgres (path% loads) "ops" "loads",
    search.postgres (path% stops) "ops" "stops" [("loadId", "load_id"), ("facilityId", "facility_id")]
  ] (maxRoots := 100) (sourceRows := 100) (mongo := [
    search.mongo (path% facilities) "directory" "facilities" [("id", "_id"), ("name", "Name")]
  ])
```

Build both binaries with `cargo build --locked --features mongodb` in
`rust/`. This enables the official driver and the existing database feature.
Bind `COHESIVE_RESOURCE_directory` to a MongoDB URI with a database name
and permissions for listing collections and reading the declared collection.
Use a standard `mongodb://` URI. The optional build omits DNS SRV support.
The resource URL stays outside the artifact. Only `build` needs the directory.

The same `visits` definition can drive its own view. Bind the Stop table
with a text primary key and reuse the directory. The host derives lookup
keys from the current Stop page in this case. It never reads Loads.

```lean
def exportVisits : IO Unit := do
  let plan ← IO.ofExcept (visits.mapping "stop/visits" 1 location%)
  plan.exportBackfill [
    visits.postgres (path% stops) "ops" "stops" [("loadId","load_id"),("facilityId","facility_id")]
  ] (maxRoots := 100) (sourceRows := 100) (mongo := [
    visits.mongo (path% facilities) "directory" "facilities" [("id","_id"),("name","Name")]
  ])
```

Standalone IDs must be unique across all Stops. The enclosing Load Search
checks them per Load. The [live test](../../rust/examples/rooted.py) compares
both published forms for globally unique IDs after dropping the Load table.

Like [RootedPage](../../src/Cohesive.Relations/Authoring/RootedPage.cs),
the host finishes the owner batch before deriving distinct lookup keys.
The [reader](../../rust/src/host/mongo.rs) validates the collection once
per build or delivery and issues one projected `$in` find per nonempty input key set
under simple collation. A cursor may require multiple network exchanges.
It drains that cursor with the same extra-row sentinel as the SQL reader.
Empty key sets skip the find. The shared snapshot evaluator indexes matches
once and preserves every Stop. Missing collections, invalid BSON, unexpected
keys and cursor errors fail the build. A failed page leaves the previous
committed cursor intact and any previous generation visible.

PostgreSQL holds the generation lock across these reads. Publication is
atomic in PostgreSQL only. Keep both stores and their bindings stable across
the whole build and any retry. During refresh each store supplies independent
observations. There is no distributed snapshot. Deliver changes to each
mapped source, including [late arrivals](#reverse-lookup-changes).

To check source errors and restart locally, pull `mongo:8.0` and
`postgres:17-alpine`, then run
`python3 -B rust/examples/rooted.py --bin rust/target/debug --postgres --mongo`
from the repository root.

## Follow optional paths across stores

The [twelve-input Load Search](https://github.com/cohesivesystems/cohesive/issues/1151)
uses four independently keyed collections and three two-hop paths. The Load
page drives Stops, Shipments, Tracking Events and Dispatch Notes. Stops read
Facilities. Loads read Carriers and Customers, whose matched rows supply the
keys for Profiles and Preferences. Equipment supplies the Equipment Type key.
The last three directories (Facilities, Profiles and Preferences) live in
MongoDB. All other inputs and the publication live in one PostgreSQL resource.

The compiler emits each shared prefix once, before its consumers. Each
optional edge can name an earlier input in the same root or child selection.
An input without output columns must feed another edge. Rust rejects unknown
or forward parents and cross-collection references at admission. The physical
plan lists the order of PostgreSQL and MongoDB reads. Empty batches do no
lookup I/O. Each read retains the source row limit and overflow sentinel.

As in [the C# page compiler](../../src/Cohesive.Relations/Authoring/RootedPage.cs),
track each distinct (input, requested key, root) before reading that input.
Only a matched intermediate propagates its owners to the next hop. If a
Load references missing Equipment, inserting it later can find that Load.
A change to an unrelated Equipment Type with the same ID cannot. Moving
Equipment between Types replaces the dependencies of every affected Load
in the same transaction as the projected documents.

Provider overlap and grouped or indexed reverse routing are independent
placement choices. The per-input row bound does not cap total dependency count. Keep sources stable
across rebuilds and retries and deliver changes explicitly after publication.

## Filter a lookup across SQLite databases

A lookup may compare a text field on its target with a named, optional
invocation argument. For example, the following declaration filters by a
customer's region without exposing that field in the output.

```lean
{ name := "Customer", via := path% customerId, input := directory,
  whereEq? := some ("region", path% region) }
```

Missing or JSON null disables that condition. An empty string is a value.
Matching is exact, case-sensitive and independent of the database collation.
A null target field cannot match a supplied string. Conditions on multiple
lookups are conjoined. The interpreter checks **every** required edge for
each root in input order before it can exclude that root. A dangling ID
on an excluded root still fails the whole request. Repeated foreign keys
retain the distinct roots, children and order of every qualifying load.

[Rooted.lean](../Cohesive/Relations/Rooted.lean) separates the logical
mapping from a `Rooted.SqlitePlacement`. Each input binds to one table in
`main`. Provide a physical name only for columns that differ. The root
requires a unique non-null signed integer ordinal. Child order still comes
from the logical sequence and identity. The placement defaults to
`.singleSnapshot`. Multiple domains require explicit `.independent`.

```lean
def databases : Rooted.SqlitePlacement where
  consistency := .independent
  tables := [
    loads.sqlite "operations" "loads"
      [("customerId", "customer_id")] (ordinal := some "ordinal"),
    directory.sqlite "directory" "customers"]

def main : IO Unit := regional.exportSqlite databases
```

This two-input illustration assumes `regional` binds just loads and customers.
The [executable fixture](../Tests/Rooted.lean) also binds children.
Run the following commands with a database-enabled SDK and paths to existing,
trusted files dedicated to the authorized dataset.

```sh
cohesive mapping Entry.lean /tmp/search.cohesive
cohesive-runtime mapping-explain /tmp/search.cohesive
export COHESIVE_RESOURCE_operations=/data/operations.db
export COHESIVE_RESOURCE_directory=/data/customers.db
printf '%s\n' '{}' '{"region":"West"}' | cohesive-runtime mapping-live /tmp/search.cohesive
```

[SQL preparation](../../rust/src/plan/query/sql/rooted.rs) groups inputs
by domain in first-use order and emits a single tagged statement per domain.
The [reader](../../rust/src/plan/rooted/live.rs) reuses the read-only SQLx
pools. Each call obtains fresh observations. An edit between statements can
be visible on one side only. No shared instant, cache, incremental view or
tenant isolation across files is implied. `mapping` remains a separate
caller-supplied snapshot mode for local testing. It accepts argument names
alongside the arrays. `mapping-live` accepts arguments alone.

The same host limits apply across all domains together. Defaults are
10,000 input rows, 8 MiB of encoded transfer and ten seconds of acquisition
time. Override with `COHESIVE_QUERY_MAX_ROWS`, `COHESIVE_QUERY_MAX_BYTES`
and `COHESIVE_QUERY_TIMEOUT_MS`. These limits bound transferred observations,
not SQLite's internal work or the size of the projected result. A read error,
duplicate ordinal, malformed field or exceeded budget publishes no partial page.

### C# comparison

The [C# acquisition guide](../../src/Cohesive.Relations/docs/EXECUTION_AND_ADAPTERS.md)
and [federated tests](../../src/Cohesive.Tests/Relations/CanonicalFederatedAdapterConformanceTests.cs)
separate native branch feasibility from local correlation. The C# benchmark
reads operations together and obtains customers separately. It validates
relationships before filtering, then maps the matching roots. Lean declares
the argument once on the target lookup instead of copying it onto each load.
The [SQLite compiler](../../src/adapters/Cohesive.Adapters.SQLite/SqliteRelationQueryCompiler.cs)
distinguishes missing edges and null fields. Keeping the keyed lookup in
Rust preserves that distinction. This profile scans complete bounded inputs.
Batching referenced customer IDs is a future optimization that must keep
missing-key evidence and the per-domain snapshot guarantee.

## Update one existing row

The C# [DTO mapper](../../src/Cohesive.Relations/Mapping/RelationDtoMapping.cs)
projects an edit into a stored DTO. In Load Search the caller then binds that
DTO to a parameterized update. Here the projection supplies both the parameter
sources and the logical destination labels. SQLite names belong to placement.

```lean
import Cohesive
open Cohesive Cohesive.Portable Cohesive.Rooted
open scoped Cohesive.Entity Cohesive.ExpressionSyntax

def LoadEdit := shape { id : text, dispatchLane : text, dispatchNote : text }

def dispatch : Rooted.Update LoadEdit where
  id := "load/dispatch"
  revision := 1
  source := location%
  edit := {
    name := "loads"
    key := path% id
    nullable := [path% dispatchNote]
    columns := projection fun e => { lane := e.dispatchLane note := e.dispatchNote } }

def main : IO Unit :=
  dispatch.exportSqlite "operations" "loads" [("note", "dispatch_note")]
```

Compile from the Lean project. The host needs the `databases` feature and an
existing file with a `loads(id TEXT PRIMARY KEY, lane TEXT NOT NULL, dispatch_note TEXT)`
table. Other columns are left alone.

```sh
cohesive mapping-update Dispatch.lean /tmp/edit.cohesive
cohesive-runtime mapping-update-explain /tmp/edit.cohesive
export COHESIVE_RESOURCE_operations=/absolute/path/to/operations.db
echo '{"id":"Z","dispatchLane":"ready","dispatchNote":null}' |
  cohesive-runtime mapping-update /tmp/edit.cohesive
```

Each line is a complete request and commits independently. The writer returns
`true` for a match, including an unchanged row, and `false` for an absent key.
An explicit null clears the note. Empty strings and whitespace survive exactly.
Missing, duplicate or unexpected fields fail. A failed invocation stops the
stream and preserves earlier commits. A lost acknowledgement can leave the
caller uncertain whether the edit committed.

This profile requires a single text primary key with exact binary matching,
TEXT for text and INTEGER for signed integers and flags. It checks the schema
inside each write transaction to detect drift and rejects target triggers.
Use a trusted schema without cascading side effects and grant write access only
to reviewed artifacts. The artifact digest checks integrity, not authorization.
This is a direct table update with last-writer-wins semantics. Use transitions
for managed entities with invariants, version checks or effects. Read-only
mapping commands cannot execute an update.

## Publish a paged GET

Keep the lookup and its optional text argument on the mapping. Attach a
`Rooted.HttpPage` when exporting the SQLite deployment. This standalone
profile serves one declared GET per artifact. It does not register routes
on an `Application` or generate a TypeScript client.

```lean
def loadsPage : Rooted.HttpPage where
  path := "/loads"
  defaultSize := 20
  maxSize := 100
  invalidQuery := ⟨400, "invalid-query"⟩
  missingRelation := ⟨422, "missing-required-relation"⟩

def main : IO Unit := regional.exportSqlite databases (some loadsPage)
```

Compile and bind resources as above. Run `cohesive-runtime mapping-serve /tmp/search.cohesive`
and request `GET /loads?region=West&offset=2&pageSize=2`. The 200 body is
an array of the third and fourth matches in root ordinal order, or fewer
if exhausted. Every request takes fresh, bounded reads. Offsets are positions
within one response's observations. Concurrent writes can move rows between
requests. The interpreter skips projection outside the requested window
and checks required references even beyond its end. A broken edge anywhere
replaces the entire page with the declared error, including `relationship`
and `referenceId`. Provider and budget failures use the host's redacted 503.
This is local pagination over bounded inputs. Applying SQL LIMIT to roots
would hide broken edges and change which matches occupy a page.

`mapping-explain` shows the effective page, text parameters and model digest.
Clients can pin that digest with `x-cohesive-revision`. Replies use `no-store`.
Lean and the host both reject ambiguous parameter names, invalid paths,
impossible bounds and errors outside the 4xx range.

The [ASP.NET binder](../../src/adapters/Cohesive.Adapters.AspNet/HttpQueryRequestBinder.cs)
supports general shape binding. Here the Load Search reference endpoint's
scalar rules take precedence over the general binder's last-value behavior.
Names are ASCII case-insensitive. Unknown names are ignored. Split before
form decoding and require valid escapes and UTF-8 for bound values.
Omitting a text argument disables its filter. An empty value matches only
empty text. Validate offset first, then count, then text, rejecting repeated
scalars even across alternate encodings. Numbers accept ASCII digits only.
The offset defaults to zero and both numeric maxima fit signed 32 bits.
Rename controls with `offset` and `pageSize`, lower `maxOffset`, or set
`invalidPageSize? := some ⟨400, "invalid-page-size"⟩` to distinguish count
errors. See the [renamed fixture](../Tests/Rooted.lean) and
[live checks](../../rust/examples/rooted.py).

## Relational pagination

Use the [page syntax](../Cohesive/Syntax/Relation.lean) with a catalog
plan that exposes the ordering fields. An ordered page is itself a relation.
A child page runs once per correlated invocation. You can project away a
key after paging. Projecting it away earlier removes the field used to seek.

```lean
open scoped Cohesive.RelationSyntax

def Seek := shape { lastPriority : integer, lastId : text }

-- The input candidates has parameters Seek and exposes priority and id.
def nextPage := page candidates fun row p => {
  orderBy
    row.priority desc after p.lastPriority
    row.id asc after p.lastId
  limit 20
}

def firstPage := page candidates fun row p => {
  orderBy
    row.priority desc
    row.id asc
  limit 20
}
```

The first binder names a result row. The second names the invocation
parameters. Lean infers integer or text from each row field and checks
the paired parameter against that type. Both selectors can traverse
required nested records. Order keys must be distinct. A continuation
uses `after` on every key. For an offset page, use the first-page form
and add `offset 40` after `limit 20`. Limits are positive. Offsets and
limits fit signed 32 bits.

The binders exist only during elaboration. The [equivalence proofs](../Examples/Proofs/Pagination.lean)
show that these declarations reduce to the same [Plan.page](../Cohesive/Relations/Plan.lean)
and [PageKey](../Cohesive/Relations/Pagination.lean) constructors used in
programmatic queries. See the [executable cases](../Tests/Queries.lean).

The order in this example means lower priorities follow the boundary,
as do greater IDs at equal priority. Both interpreters use signed integers
and UTF-16 ordinal text. Nulls and optional paths are outside this profile.
The [Lean reference](../Cohesive/Relations/Pagination.lean) and
[Rust evaluator](../../rust/src/plan/query/page.rs) check uniqueness on
the complete input, even when the duplicate would fall beyond the window.
Add a durable identity to break ties. A tie produces `invalidPage` and
no rows. Observed uniqueness on one invocation cannot establish uniqueness
on future data. Sorting consumes the query work budget.

### Placement and prior art

[C# query nodes](../../src/Cohesive.Relations/IR/LogicalQueryNodes.cs) separate
offset and keyset boundaries from cursor encoding. The [in-memory interpreter](../../src/Cohesive.Relations/Execution/RelationQueryInMemoryInterpreter.cs)
compares strictly after the retained order, with a separate window per root.
Lean keeps ordering inside the page operator so a keyset has no unbound
order dependency. An explicit `pagination` capability covers the whole
tree, including nested pages. `cohesive-runtime explain` reports the
`orderedPage` requirement and placement.

| C# adapter reviewed | Evidence needed for a corresponding native plan |
| --- | --- |
| [PostgreSQL](../../src/adapters/Cohesive.Adapters.Postgres/PostgresRelationQueryCompiler.cs) | Strict keyset predicates with compatible collation, direction and null order |
| [SQLite](../../src/adapters/Cohesive.Adapters.SQLite/SqliteRelationQueryCompiler.cs) | Total order and text encoding evidence. Binary UTF-8 and UTF-16 ordinal order can differ |
| [Cosmos DB](../../src/adapters/Cohesive.Adapters.Cosmos/CosmosRelationQueryCompiler.cs) | Comparable keys, supported orderings and complete mixed-direction boundaries |
| [Elastic](../../src/adapters/Cohesive.Adapters.Elastic/ElasticRelationQueryCompiler.cs) | Stable search view and compatible continuation keys |

### Native page placement

The [PostgreSQL and SQLite planner](../../rust/src/plan/query/sql/page.rs)
accepts a final page over one partition-scoped scan. It can retain a direct
projection, a text lookup and an optional equality to a flag literal.
Enumerating a partition requires `allowPartitionDriver`. The planner also
supports [joined rows and totals](#paging-joined-rows-and-totals) under
additional cardinality checks. An unavailable placement returns a
diagnostic without executing a partial plan.

Consider [seekLines](../Examples/Demand.lean). For an active reservation
of order A at (3, "B"), the next page includes other active lines of that
order with quantity 3 and ID greater than "B", then smaller quantities.
Only the caller supplies the partition. Arguments are typed and bound in
the statement. The same order supports a first page without boundaries
and an offset window. Each call takes a fresh statement snapshot. Changes
to sort keys between calls can move a row across the boundary.

To inspect both dialects from `lean/`, run the following with the SDK on PATH.
Use the example claims only for data that satisfies them.

```sh
cohesive query Examples/ReservationPage.lean /tmp/page.cohesive
for db in postgres sqlite; do
  jq '.bindings[0].adapter.pageAccess = {
        uniqueWithinPartition: ["orderId", "id"],
        asciiFields: ["id"],
        orderedIndexes: []
      }' "Examples/Placement/$db.json" > "/tmp/$db-page.json"
  cohesive-runtime explain /tmp/page.cohesive "/tmp/$db-page.json" |
    jq '{location, pageIndex, stages, rejected}'
done
```

[PageAccess](../Cohesive/Portable/PlacementWire.lean) is deployment evidence.
For direct pages the operator attests that the listed fields identify a row inside
each partition. Exclude the partition itself. Every unique field must be
fixed by equality or appear in the sort. Rust resolves aliases to source
fields and rejects repeated or fixed sort columns. For example, fixing
`orderId` leaves `id` as the tie-breaker. A false uniqueness claim can
hide a duplicate beyond the limit. The runtime trusts the declaration and
does not inspect the live catalog or rescan a table for duplicates.

Like the C# PostgreSQL profile, this profile caps pages at 1,000 rows.
It follows the SQLite compiler's tuple coverage rule, so the final
column alone need not be unique. Both targets require exact non-null
encodings and ASCII evidence on ordered text fields. This restriction
keeps PostgreSQL C and SQLite BINARY comparisons consistent with UTF-16
ordinal order. General Unicode ordering and nullable keys remain open.
A common limit of 32 index terms bounds SQL size, including equality keys.

### Reading the index advice

`pageIndex.keys` lists the partition, lookup and flag equalities, then the
ordered fields with their directions. `keySql` uses the same physical
names and collations as the statement. For the SQLite example it yields

```sql
"partition" COLLATE BINARY ASC, "orderId" COLLATE BINARY ASC,
"released" ASC, "quantity" DESC, "id" COLLATE BINARY ASC
```

The existing scoped index is sufficient to admit a query that needs a
sort. If even that prefix is missing, `explain` retains the proposal with
a `scopedIndex` rejection. Review costs and apply any DDL separately.
After verifying the index, add its logical keys to `orderedIndexes` and
approve the new physical fingerprint. A declared ordered index can itself
supply the required scoped prefix. `covered` means an index starts with
the suggested fields in sequence, with compatible binary collations and
all varying directions either matching or reversed together. Equality
directions and trailing columns are immaterial. Ordinary `indexes`
alone carry no direction evidence. The advice does not predict cost,
permutation equivalence, inclusion of projected columns or optimizer choice.

For uniform directions the compiler emits a strict tuple comparison.
For mixed directions a leading inclusive range can use the index and
a strict lexicographic predicate handles ties. Large tie groups may still
require additional filtering. The [live checks](../Tests/Live.py) install
the proposed index in disposable databases, inspect both plans for a
range and absence of a sort, and compare returned rows against Lean.
PostgreSQL disables sequential and bitmap scans for this eligibility
check only. The driver comparisons use normal planning.

### Paging joined rows and totals

The [fulfillment example](../Examples/Demand.lean) uses the same page
operator at two different points in the query.

```lean
def seekStockLines := page linesWithStock fun row p => {
  orderBy
    row.units desc after p.afterQuantity
    row.line asc after p.afterId
  limit 2
}

def seekDemand := page rankedDemand fun row p => {
  orderBy
    row.total desc after p.afterUnits
    row.product asc after p.afterSku
  limit 2
}
```

**Joined lines.** A reservation with no inventory match still contributes
one row with absent stock. Two matching inventory records would repeat
the same reservation ID. Before accepting the page the planner checks
that the left order covers the reservation key and the partition-scoped
right lookup is unique on SKU. A nonunique index on SKU alone supplies
access but cannot certify that guarantee. The right partition predicate
stays in the join condition so a missing match survives.

**Grouped totals.** The example groups by order ID and SKU. The lookup
fixes order ID, so the projected SKU (`product`) breaks ties between
equal totals. Sorting only by the sum is rejected even if today's totals
happen to differ. The [grouped planner](../../rust/src/plan/query/sql/page/grouped.rs)
traces each varying key through aliases to check coverage and ASCII
evidence. The driver can declare `uniqueWithinPartition: []` for this
case. The grouping itself establishes uniqueness.

The compiler evaluates the whole bounded input, then applies HAVING and
the exclusive seek to the completed groups. An overflow in any group fails the
whole page, even when the window would otherwise be empty. All error checks and work probes run
independently of the result limit. Only the selected window is packed for
the driver. This saves result transfer but still requires aggregation and
can require sorting the computed totals on every call.

A join before grouping may produce multiple matches. Each contributes to
the measures. A join after grouping must preserve each group's identity.
The [fixtures](../Tests/Queries.lean) exercise both directions and a
failure outside an empty page. Direct joined pages support one left join
with direct projections. Grouped pages support one grouping level on a
scoped lookup with direct keys and optional flag equality. Right inputs
must be direct scans in the same database domain. Nested pages, correlated
bindings, optional ordering fields and cross-database pages require a
different placement.

To inspect the [stock](../Examples/StockPage.lean) and
[demand](../Examples/DemandPage.lean) exports, run from `lean/` with the
SDK and jq on PATH. These offline examples assume ASCII line IDs and SKUs
and at most one inventory record per SKU in each partition.

```sh
work=$(mktemp -d)
for page in Stock Demand; do
  cohesive query "Examples/${page}Page.lean" "$work/$page.cohesive"
  for db in postgres sqlite; do
    jq '.bindings[0].adapter.pageAccess = {
          uniqueWithinPartition: ["orderId","id"], asciiFields: ["id","sku"], orderedIndexes: []
        } | .bindings[1].adapter.pageAccess = {
          uniqueWithinPartition: ["sku"], asciiFields: [], orderedIndexes: []
        }' "Examples/Placement/$db.json" > "$work/$db.json"
    cohesive-runtime explain "$work/$page.cohesive" "$work/$db.json" |
      jq '{query, location, pageIndex, pageInputs, rejected}'
  done
done
```

Read `pageInputs` by logical scan path. Each entry names the source binding
and gives physical SQL terms for that occurrence.

| Report entry | Suggested keys for this example | What the index can do |
| --- | --- | --- |
| Stock `pageIndex` | partition, orderId, released, quantity DESC, id ASC | Seek the ordered reservation input |
| Stock `joinLookup.index` | partition, sku | Probe inventory. A scoped equality index is sufficient for access |
| Demand `groupInput.index` | partition, orderId, released, sku | Restrict the scan and cluster contributing rows by SKU |

The demand plan omits `pageIndex`. No base column contains the sum.
On the small live fixture both engines used the ordered reservation and
inventory indexes for the join. SQLite chose the suggested grouping
input index. PostgreSQL chose its shorter partition and order index.
Both sorted the grouped result. Check representative plans and index
maintenance costs before deploying additional indexes.

## Cursor GETs

A live rooted mapping already has a total order, its unique signed root
ordinal. It uses that key directly in the [shared window](../../rust/src/plan/window.rs).
It does not need a visible ID in each projected item. For example, change
the offset binding above to a cursor binding.

```lean
def cursorPage : Rooted.HttpPage := { loadsPage with
  position? := some (.cursor "after")
  invalidCursor? := some ⟨400, "invalid-cursor"⟩ }
```

Configure `COHESIVE_CURSOR_KEY` with 32 random bytes in lowercase hex.
Keep it outside the model. Use the same key on replicas for one dataset
and distinct keys across authorities. Startup fails without a valid key.
The [host](../../rust/src/host/http/cursor.rs) authenticates a versioned
ordinal, artifact digest and exact bound text filters with HMAC-SHA256.
The token exposes its ordinal. It provides neither confidentiality nor
authorization. Rotation invalidates existing cursors.

Request `GET /loads?region=West&pageSize=2`. The [response contract](../Cohesive/Portable/RuntimeWire.lean)
contains `items` and `pageInfo` with `limit`, `startCursor`, `endCursor` and
`hasNextPage`. If more matches exist, send `endCursor` as `after` with the
same filters. Page size may change. Empty pages have two null cursors.
Resumption seeks strictly past the old ordinal even when that row has
been deleted. Keep ordinals immutable and never reuse them. Both files
are read afresh, so changes in eligibility may affect later pages.
No snapshot spans requests. A broken required relation anywhere, including
before the cursor, still invalidates the response.

The [C# API modes](../../src/Cohesive.Api/ApiPagination.cs) also include
skip and page number. Set `position? := some (.skip "skip")` with
`pageSize := "limit"`, or `position? := some (.pageNumber "page")`.
Page numbers start at one and the derived offset must fit `maxOffset`.
These modes preserve the existing array response. Alternate positions
reject a simultaneous `offset` argument. The signed cursor envelope is
currently available on the standalone rooted GET. The catalog node uses
typed arguments for its boundary independently of HTTP.

## Stored point projections

The [maintenance contract](../Cohesive/Storage/Materialization.lean) selects
transactional publication or asynchronous catch-up. The latter accepts
`.eventual` or an inclusive freshness bound in milliseconds, such as
`.bounded 3000`. The [PostgreSQL realization](../../rust/PUBLICATION.md)
checks pending changes per key at read time. A missed bound makes that
key unavailable until catch-up. API routes and physical column names stay
independent of this policy.

An independent `.projection reporting` resource consumes a change feed
from the PostgreSQL coordinator. Declare it in the resource list and bind
the same logical name in `store`. The compiler rejects transactional
maintenance across databases. See [independent publication](../../rust/PUBLICATION.md#independent-postgresql-projection-database)
for target enrollment, exact settlement and the read observation boundary.

## Keyed corrections on external rows

A correction exposes one logical integer on an existing row. The API owns
the URL prefix, ordered text key, JSON label and inclusive range. The
deployment must independently grant replacement of that column. A read
table on its own remains read-only.

```lean
def scanners : Api := {
  name := "scanners"
  endpoints := [
    .correction "stockUnits" "/v2/picking-stock" Stock
      [fun s => s.location, fun s => s.sku] (fun s => s.units)
      "milli" 0 2147483647000]
}

def stockTable := readScaled Stock "picking_stock"
  [fun s => s.location, fun s => s.sku] (fun s => s.units)
  "units_milli" 1000 (writable? := some (fun s => s.units))
```

Append one URL segment per key, in declaration order. GET and PUT on
`/v2/picking-stock/W37/part` both return a single-member JSON object such
as `{"milli":375}`. PUT accepts exactly that shape with an integer inside
the declared interval. Invalid JSON, duplicate or extra fields and invalid
values fail with 400 before executing SQL. Missing rows return 404. PUT
requires a JSON media type. Bounds must fit the exact JavaScript integer
range. The deployment fingerprint covers the paired endpoint, which
reserves the path for both methods.

The PostgreSQL adapter requires a catalog query using the exact source, a
dedicated public table and a verified primary key of non-null text columns.
Call `verify()` before serving and exclude concurrent schema changes.
Direct fields use non-null bigint. A scaled field reads the precise bigint
when present and otherwise multiplies the legacy integer by the factor.
PUT updates just the precise column with a bound value and returns the
database result in the same statement. A trigger rewriting the requested
value, including a rewrite to NULL, causes rollback before the host replies.
Missing migration evidence prevents online admission.

An unreadable request body returns 400 and an oversized body returns 413.
GET outside the declared range and PUT with a rewritten result return
500 `correctionMismatch`. Check the stored data and database triggers before
retrying. A failed database operation returns 503 `repositoryUnavailable`.

The C# warehouse reference in `tasks/online-quantity/Quantities.cs` maps
the same two operations using Npgsql. This profile keeps its existing-row
semantics and uses the shared SQL renderer. Legacy scanner rounding and
same-value write detection still require the migration's synchronization
triggers. The last serialized replacement wins. External edits bypass
entity transitions and workflow receipts. Use a transition for invariant
checks, events or durable command deduplication. This profile does not
offer multi-field patches, upsert or a SQLite HTTP realization.

[Lean admission examples](../Tests/Keyed.lean) and the
[Rust conformance test](../../rust/tests/keyed.rs) exercise the same
deployment bytes, including invalid authority and key edits.
The [HTTP suite](../../rust/examples/fulfillment/remainder.py) checks actual
row values and lock release from a second PostgreSQL session.
