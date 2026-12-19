# Query materialization

[Lean source](../lean/Cohesive/Publication.lean) · [Checked example](../lean/Tests/Publication.lean) · [Planner](src/plan/publication.rs) · [PostgreSQL adapter](src/host/postgres/publication.rs)

A point query defines the result for one current entity. It can be bound to
a direct GET, a materialized GET, or both. Each expression sees the same
row. For a packed order the example selects the released amount under a
hold and the remaining units otherwise. Every other status contributes
zero. A missing source has no result.

```lean
open Cohesive Cohesive.Storage Cohesive.Infra Cohesive.Portable Remainder
open scoped Cohesive.Entity Cohesive.ExpressionSyntax

def available := query Purchase "example/available" 1 {
  select {
    id := entity.id
    units := if entity.status == .packed then
               if entity.held then entity.released else entity.remaining
             else 0
    held := entity.held
    state := entity.status
    label := if entity.held then "held" else "free"
  }
}

def published := materialize available {
  key := id
  maintenance := .transactional
}

def dispatchApi : Api where
  name := "dispatch"
  endpoints := [
    .get "direct" "/direct/{id}" available,
    .get "available" "/available/{id}" published,
    .get "alias" "/alias/{id}" published
  ]

def output := store published (.postgres Benchmark.database) {
  table := "available_orders"
  columns := { id := "order_key", units := "count_units" }
}
```

## Binding the result

1. [`materialize`](../lean/Cohesive/Storage/Materialization.lean) declares
   the text result field that identifies each row. With `.transactional`,
   a source write and all its maintained results must commit together.
2. Append `dispatchApi` to `service.apis`. Both stored GETs reference the
   same declaration. Register `available` in the entity module for the
   direct GET. Stored reads need no direct endpoint or direct registration.
3. Set `materializations := [output]` on the infrastructure passed to
   `realize`. A store can also remain private. The checked example maintains
   a second table from the same root without exposing it over HTTP.

Lean and Rust check the query identity, revision and projection. A stored
GET needs exactly one matching store. Missing bindings,
duplicate tables and conflicting operations fail deployment. Stored routes
use the usual API namespace and route checks. Adding an alias or changing
a stored route changes the deployment revision and leaves the database pin
intact. The pin includes the maintained queries and their table layouts.

The C# [reader selection](../src/Cohesive.Api.Execution/Services/ServiceMaterializedReadSelection.cs)
and [PostgreSQL routing](../src/adapters/Cohesive.Adapters.Postgres/PostgresMaterializationBackendRouter.cs)
also separate reader admission from backend placement. C# supports eventual
readers with additional evidence. Every selected PostgreSQL database
requires synchronous commits even for asynchronous maintenance. Column names default to the query
labels. Use explicit mappings for physical naming conventions such as
snake case.

The [C# expression lowerer](../src/Cohesive/Authoring/ExpressionLowerer.cs)
and [PostgreSQL compiler](../src/adapters/Cohesive.Adapters.Postgres/PostgresRelationQueryCompiler.cs)
preserve the selected branch and the result encoding. Here the Lean type
index enforces matching scalar kinds, including enum identity. The Rust
binder independently checks both alternatives before execution. The evaluator
takes only the selected branch. PostgreSQL uses CASE and compares text using
ordinal equality. The current profile admits required scalars only. It has
no optional-field presence rules or SQLite maintenance adapter.

The key must directly select the entity identity. The adapter quotes
physical names and creates columns of type text (including
enum tokens), boolean or bigint. The PostgreSQL JSON projection admits
2–50 fields including the key. The published GET pins the deployment and
reads the published value from this table. Without pending work, removing
a target row gives 404 until repair or
another source write, even while a direct read can still return the row.

Re-export deployments for `postgres-serial/13`. An existing unmaterialized
source with the exact base pin can install the declared set in one step.
Changing an installed set, including the maintenance policy,
requires an explicit migration or a fresh store.

## Asynchronous maintenance

Keep the same query, API and store. Choose how long a read may observe the
previous result after a source change.

```lean
def published := materialize available {
  key := id
  maintenance := .asynchronous (.bounded 3000)
}
```

| Maintenance | A GET for a changed key |
| --- | --- |
| `.transactional` | The commit publishes the new result. |
| `.asynchronous .eventual` | Returns the last published row or 404 until catch-up. |
| `.asynchronous (.bounded 3000)` | Allows that result for up to 3,000 ms, then returns HTTP 503 with code `materializationStale` until catch-up. |

The bound is an inclusive read safety condition. It cannot guarantee that
a worker finishes by the deadline. Lean and Rust require 1–2,147,483,647 ms.
[Lean's reference decision](../lean/Cohesive/Storage/Materialization.lean)
treats an idle key as current regardless of its last update time.

For a local view the database checks the oldest outstanding change and the stored result
in one statement snapshot, including for missing rows. It uses the database
clock at capture, which can precede commit and conservatively reject a read
early. A future marker also fails closed. This requires a reliable primary
clock and uninterrupted change capture. The bound applies at observation
time, excluding network transit. Every alias shares that policy.

### Local progress and recovery

1. A source trigger records the affected keys in the logged
   `cohesive.publication_work` table, even while the host is down.
   Repeated changes keep the earliest pending timestamp. Each view has one
   marker per outstanding key. Moves record both identities.
2. Each serving host runs a [worker](src/host/postgres/publication/deferred.rs)
   that claims up to 64 keys per view with `FOR UPDATE SKIP LOCKED`.
   It reads the latest committed source rows, replaces changed outputs and
   removes deleted ones. Intermediate versions can coalesce.
3. The claim, publication and removal of work commit together. Concurrent
   source writers for those keys may wait and enqueue again. A crash or
   target failure rolls back the batch and preserves its original ages.
   Hosts retry from the database. A persistent error can stall a batch
   until the operator fixes it. Monitor the oldest pending time per target.
4. Seed and resync build the full baseline before commit. Repair locks the
   source and queue, reconciles local targets and settles outstanding work
   atomically. Idle polling takes place every 50 ms. At least one serving
   host must be running for incremental catch-up.

## Independent PostgreSQL projection database

Keep the asynchronous query and API above. Bind its output to a second
database with a separate connection and its own server version requirement.

```lean
def reporting : Postgres := { Benchmark.database with connection := "reporting" }

def output := store published (.projection reporting) {
  table := "available_orders"
  columns := { id := "order_key", units := "count_units" }
}
```

Include both `.postgres Benchmark.database` and `.projection reporting`
in `infrastructure.resources`, with `materializations := [output]`.
Supply PostgreSQL URLs through `COHESIVE_RESOURCE_primary` and
`COHESIVE_RESOURCE_reporting`. The [two-server example](../lean/Tests/Publication.lean)
also keeps a private transactional view on the source.

The compiler derives the change feed from the source owner and independent
placement. A projection resource cannot own entities or satisfy transactional
maintenance. This profile still requires globally distinct view table names,
one PostgreSQL ledger, scope partitioning and one input per output key.
Both databases require fsync, synchronous commit and read committed isolation.
Use designated databases with stable connection routing and exclusive schema
management. The target holds only projected values and enrollment metadata.

### Installation and repair

1. Run `seed` or install the view on the exact base using `resync` as below.
   Source setup commits the trigger, source generation and change capture
   first. Each target then gets a full baseline in a separate transaction.
   The source fences writers for that view's scan. Transfer uses keyset pages
   of up to 256 rows and a temporary table of seen keys to remove extras.
2. After the target commits, the source records the receiver identity and
   clears covered work. If setup reports **source committed**, fix the target
   and rerun `resync` against the same configuration. Do not reseed.
   Startup checks both enrollment identities and the declared tables.
   A different database cannot take over an enrolled view automatically.
3. Run `inspect-infra` before serving. Check the `secondary` entry for
   `coalescedKeys` and `afterTargetCommit`. A restored older copy can
   retain valid identities with stale data. Stop hosts and resync after a
   restore or other loss of continuity. Replacing an authority requires an
   explicit migration.

### Delivery and read guarantees

The [pull adapter](src/host/postgres/publication/feed/source.rs) reads
up to 64 pending identities and their current projected rows in one
statement. Missing rows are deletions. Every source mutation rotates its
opaque delivery token while retaining the earliest unprocessed timestamp.
There is no assumption about serial numbers following commit order.

The [target adapter](src/host/postgres/publication/feed.rs) locks the
view's enrollment row **before** pulling a page. This serializes competing
hosts for that view without holding source writer locks during incremental
delivery. It commits conditional replacements and deletions before settling
the exact delivered tokens at the source. An intervening source change
survives the older acknowledgement. A lost acknowledgement can replay a
page. Reapplying unchanged values preserves the existing tuple.

After startup an eventual GET reads the target directly. A bounded GET
checks the source key first, then reads the target. Settlement proves an
earlier target commit. The freshness decision is as of the source observation,
including for a missing result. Source failure prevents a bounded read.
Delayed settlement can conservatively return 503 even after publication.
There is no shared database snapshot, atomic multi-key visibility or durable
event history. This adapter coalesces intermediate versions.

## Local installation and repair

Use an isolated database with one synchronous PostgreSQL coordinator, the
default scope partition and a dedicated public target table. Supply the same
`COHESIVE_RESOURCE_<connection>` URL to each command.

- A fresh `seed` installs the target before inserting the seed rows.
- To add the publication to an existing installation, stop older hosts, back up
  the database, then run `COHESIVE_SETUP=1 cohesive-runtime resync DEPLOYMENT`.
  The previous storage pin must match exactly with only the publication absent.
  The command creates the table and trigger, checks live storage, builds the
  initial result and changes the pin in one transaction. Existing tables with
  the requested name cause installation to fail. A different published contract
  requires an explicit migration.
- Run `cohesive-runtime inspect-infra DEPLOYMENT` before serving. Startup checks
  the pin, logged target, primary key, column types, trigger events, enablement
  and function body. It does not scan all data. Normal hosts have no setup flag.
- To recover missing, stale or extra rows, rerun the same resync command.
  Repair holds writer locks on the ledger and target while scanning current
  rows. Readers can still see the last committed target. Repeating the repair
  preserves unchanged tuples. The host's 15-second statement timeout applies.
  This synchronous operation is intended for bounded stores.

## Guarantees and assumptions

The PostgreSQL adapter uses an AFTER ROW trigger on the entity ledger.
INSERT, UPDATE and DELETE maintain the affected keys, including the prior key
on a move. Failure of transactional maintenance or asynchronous capture
aborts the source transaction. A later worker failure leaves the source
committed. Rolled-back writes
publish nothing. External writers must preserve the admitted schema, identity
and route, fire ordinary triggers and have the required table privileges.
Use exclusive schema management. TRUNCATE, disabling triggers, replica-mode
writers and independent edits to the queue or target break the change contract.
Restore the trigger configuration and resync before relying on the view.

The SQL DSL constructs the scoped source projection and point read. PostgreSQL
owns the trigger DDL, OLD/NEW handling and conditional conflict update. Both
local repair and incremental delivery use the same compiled projection. No runtime request data
enters SQL syntax.

The C# [per-input contract](../src/Cohesive.Storage/Materialization/Authoring/PerInputMaterialization.cs)
also requires complete keyed replacement and handling of both images.
[C# async rows](../src/adapters/Cohesive.Adapters.Postgres/PostgresAsyncRows.cs)
and the [logical replication source](../src/adapters/Cohesive.Adapters.Postgres/PostgresLogicalReplicationMaterializationChangeSource.cs)
separate baseline, catch-up, durable progress and source settlement.
The [C# convergence contracts](../src/Cohesive.Storage/Materialization/MaterializationConvergenceContracts.cs)
evaluate feed coverage, settlement and evidence age. Here the source and
queue share a commit, and each point projection depends on one key.
A pending marker therefore covers the complete impact of that key without
a replication slot or a separate feed checkpoint. This evidence does not
establish cross-authority freshness until the remote commit and exact
settlement described above. Joins and whole-result snapshots need separate
coverage evidence.

The [C# pull conformance tests](../src/Cohesive.Tests/Storage/PullChangeSourceAdapterConformanceTests.cs)
and [synchronization tests](../src/Cohesive.Tests/Storage/MaterializationSynchronizationExecutorTests.cs)
motivate the bounded pages, identity fences, conditional replay and independent
settlement tests. PostgreSQL logical replication can preserve transaction
boundaries. The [Cosmos managed feed](../src/adapters/Cohesive.Adapters.Cosmos/CosmosManagedMaterializationChangeSource.cs)
uses provider-owned positions and manual checkpointing. Latest-version upserts
alone cannot supply the required delete coverage. This Rust implementation
uses a transactional trigger on PostgreSQL and makes no claim of either
native replication or Cosmos support.
Shadow comparison, progressive promotion and asynchronous rebuild generations
remain outside this profile.

The [live tests](examples/fulfillment/remainder.py) cover aliases, private
views, source and worker failure, stale presence and absence, clock anomalies,
multi-batch catch-up, key moves, competing hosts, restart, repair and drift.
The independent case also forces target failure, lost settlement, a concurrent
write during delivery and interrupted installation on two PostgreSQL servers.

## Online publication of an ordered page

[Picking.cutover](../lean/Examples/Cutover.lean) keeps the ranked query, its
GET view and the historical importer intact. Its deployment adds

```lean
pagePublication? := some (publishPages "picks" Assignment (path% location)
  "search" "warehouse-pick-pages" "/warehouse-publications")
```

Each distinct assignment location supplies one input to the existing
ordered view. The document has a `location` key and an `items` array.
The GET continues to return just that array. Admission checks the endpoint,
the stored text key and the control path. A bounded flat array of text,
signed 32-bit integers and flags is supported. The operator asserts that
the input set is complete and every other key yields an empty array.
Retired keys stay enrolled so moving the last assignment refreshes both
locations. Keys must fit the host's ASCII identifier alphabet and 512 bytes.
The default lifetime limit is 64 keys. Exceeding it stops progress and
logs an error. Size the deployment before use.

Use one synchronous PostgreSQL authority, one serving process and one
exclusively owned Elasticsearch alias. Supply `COHESIVE_RESOURCE_search`
as a loopback port and the coordinator as usual. The conformance adapter
uses the existing bounded system curl transport, with a 1.2 second timeout
and 4 MiB response limit. This profile has no credentials or TLS. Use an
isolated test cluster. The generation stores documents for realtime GET by
ID, with field indexing disabled. Full-text queries are outside this profile.

Create the external source tables before seeding. For an existing installation,
stop writers and hosts, check the previous storage pin, install the new pin
and apply [cutover.sql](src/host/postgres/cutover.sql) in the offline migration.
This requires trigger privileges on every declared source. Writers need access
to the epoch and enrollment tables. The host verifies the triggers before
serving. Keep the schema stable and triggers enabled. POST the control with
an empty body to start or resume (202). GET reports Building until activation,
then Active. The service must reach PostgreSQL at startup. After activation
each request reads through the alias even during a source outage. A missing
document gives an empty array. A lost index or malformed response fails the read.

### Capture and recovery

The C# benchmark repair uses a PostgreSQL dirty queue and
`ElasticPerInputDocuments`. This implementation shares the whole-document
contract, alias promotion and replay of unconfirmed writes. It uses one
transactional change counter for all participating tables. This also covers
indirect changes such as a line moving between orders. Zero-row polls leave
the counter alone. Truncation explicitly invalidates the set.

The worker serializes on the publication row and reevaluates every enrolled
key once per observed change epoch. Each page sees one committed catalog
snapshot. Writers can continue during replacement. A final counter lock
fences promotion. A changed counter causes another pass. An acknowledged
alias swap can be rediscovered after a lost local commit. A separate
PostgreSQL sequence supplies increasing external versions to fence late
requests. Only the committed checkpoint enables the new reader. There is
no distributed transaction or exactly-once delivery guarantee.

This trades per-key impact analysis for extra writes, a shared counter and
a need for a quiet interval during activation. Active pages converge
independently. A sustained write stream, source outage or unavailable target
can delay progress indefinitely. The benchmark's two-second deadline is an
observed case, not a guaranteed bound. Treat loss of the generation or a
rollback of the version sequence as an operator recovery event. Only first
publication is supported. Rolling generation replacement and retirement
require a separate policy.

### Reassignments and independent review delivery

[Picking.reassignment](../lean/Examples/Reassignment.lean) adds a typed
child-to-parent edge to the published view. When a picking line changes
orders, both locations may lose an eligible ticket. The base profile would
replace even an unrelated location's Elasticsearch document. With the
edge declared, PostgreSQL marks the pages of both parents dirty and retains
one occurrence per changed row. Reversal followed by the original move
creates three occurrences. Identical parent values, inserts and deletes
still affect search but produce no review. Rollback discards both effects.

This profile requires a serial writer, non-null text selectors, single text
keys, a single coordinator and one hosted publication. The author asserts
that a child contributes only to the page selected by its parent. Admission
checks physical bindings against the query inputs and their revisions.
It cannot establish that semantic dependency for arbitrary queries. Keep
the base profile for cross-page dependencies. Any parent change, truncation
or change outside the edge sets a broad watermark that survives subsequent
selective invalidations. Missing parents contribute no page until assigned.

For an existing cutover, stop writers and hosts. Verify that the sole new
pin field is `reassignment` and apply the new pin and
[reassignment.sql](src/host/postgres/reassignment.sql) offline before
restarting. Keep the existing alias, generation, published epoch and version
sequence. The installation may be repeated. A fresh seed installs both
scripts. Writers need read access to the parent, update access to page
keys and the counter, and insert and identity sequence privileges for the
move log and pending queue. Capture starts at installation with no synthetic
history. The host checks the trigger and its column arguments at startup.

Both control prefixes accept empty POSTs to `/pause` and `/resume` (200).
Each worker holds its own control row through commit. Pause waits for a
local attempt to settle and survives restart. It cannot recall a request
already sent to Elasticsearch. The review prefix also accepts `/replay`
(202), which queues all retained occurrences even while paused. GET on the
review collection joins delivered IDs to the move log and returns the full
history in numeric occurrence order with string IDs. Sequence gaps are
legal. This order matches the benchmark's serial updates and does not
establish commit order for concurrent writers.

As in the C# repair, a receipt and removal from the queue commit together
in batches of 64. Redelivery is harmless. This PostgreSQL adapter projects
the three declared labels with a fixed ordered join. The C# native repair
uses a parameterless relation. Both log retention and the full response
grow with history. This is a bounded workload profile with no pruning
policy or general change-feed API.
