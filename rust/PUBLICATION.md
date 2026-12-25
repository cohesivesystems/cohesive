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

Re-export deployments for `postgres-serial/15`. An existing unmaterialized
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
uses pooled in-process HTTP/1 with no proxy or redirects. The pool may
reconnect if a stale socket returns an unwritten request. A lost reply
remains unconfirmed. Each request has a 1.2 second deadline including
reconnection and a 4 MiB response limit.
The coordinator retains at most 32 projected pages at once and honors
smaller destination limits. Elasticsearch sends up to 32 replacements
per bulk request with at most 1 MiB of encoded NDJSON. A larger individual
page uses a separate versioned PUT under the original page limit.
Bulk success requires matching ordered item acknowledgments for every
generation, ID and version with no failed shards. A partial or ambiguous
outcome can leave visible writes but cannot advance progress. Replay
uses a fresh higher external version. This profile has no credentials or TLS. Use an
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

A worker uses one dedicated PostgreSQL session per running page publisher.
Use a direct connection or a session-preserving proxy. Transaction pooling
cannot carry the session advisory lock across requests. Stop publishers
using the previous row-lock protocol before starting the new workers.

Admission checks the pause and publication rows, takes the database-wide
page advisory lock and commits before sending any document. This keeps
bulk HTTP calls outside a SQL transaction. Each page reads one committed
catalog snapshot. A second publisher skips the pass while the first owns
the lock. A failed or cancelled attempt drops the session, releasing the lock.
A final transaction checks the epoch under a row lock. A changed counter
causes another pass. The initial alias promotion still holds this final lock
until the checkpoint commits so writers cannot invalidate the staged
generation between validation and activation. An acknowledged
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

### Streams and occurrence materialization

[Picking.reassignments](../lean/Examples/Reassignment.lean) observes updates
to a single declared catalog source. The [Lean definition and reference
interpreter](../lean/Cohesive/Storage/Streams.lean) select required text
fields from each image. Image names are lexical. The portable plan carries
the exact stream and source revisions, the changed field and the ordered
output labels with their image selectors.

```lean
def reassignments := changes "warehouse/reassignments" 1 Line fun before after => {
  where before.order_id != after.order_id
  select {
    lineId := after.id,
    previousOrderId := before.order_id,
    orderId := after.order_id
  }
}

def reviews := materialize reassignments {
  identity := .occurrence
  maintenance := .asynchronous .eventual
}
```

A GET such as `.get "listReviews" "/fulfillment-reviews" reviews` belongs
to an API. A deployment can retain several streams without exposing any
GETs or running a page publisher. Each stream store has its own optional
POST control prefix. A deployment uses one synchronous PostgreSQL coordinator.
Update streams require an external read table with a catalog schema. The current fragment
supports an inequality on one direct text field, text projections, and
asynchronous eventual delivery. The field `id` is reserved for the string
occurrence ID. The full collection is returned in numeric occurrence order.

The [adapter](src/host/postgres/changes.rs) captures the projected payload
and pending occurrence in the source transaction. Inserts, deletes,
same-value updates and rolled back updates produce no events. A reversal
followed by the original change produces three events. As in the C# repair,
delivery commits membership and dequeue together in batches of 64. Replay
queues all retained IDs, including while paused. GET joins the delivery
receipts to the captured payloads. IDs can have gaps and the ordering
assumes a serial writer. A global sequence cannot establish concurrent
commit order. Stored history has no retention limit.

Stream workers lock a control row through commit. Page pause and resume
try to take the publication gate in a short transaction. While a publisher
owns it, the host releases its connection and retries every 25 ms. A full
pass can exceed the 15-second SQL statement timeout. No overall wait bound
is promised. The successful transaction holds the gate until the control
row commits. POST `/pause` and `/resume` return 200 after commit. A pause
survives restart and cannot recall a request already sent to Elasticsearch.
Only occurrence stores expose POST `/replay` (202).

### Named publications and transactional outbox

A row update can tell us that available stock fell. An explicit publication
can tell us that a reservation succeeded. Both are `Storage.Stream` values.
[Atomic fulfillment](../lean/Examples/Atomic.lean) subscribes only to the
named fact from [takeStock](../lean/Examples/Shared/StockEvents.lean).

```lean
def reservationHistory := materialize (events StockReserved from takeStock) {
  identity := .occurrence
  maintenance := .asynchronous .eventual
}

def atomicDeployment := realize atomicService { localInfra with
  streamStores? := some [{ view := reservationHistory }] }
```

Use `events StockReserved` for all matching commands. A producer restriction
checks membership in the signature. Lean also checks the entire event shape
against the linked application. Rust resolves exact event and producer
revisions against the admitted named outputs. Anonymous emissions cannot
satisfy a subscription. Each stream identity has one source definition per deployment. Several
subscriptions can consume it independently. Multiple GETs on one subscription
read the same delivered history.
For example, adding `.get "history" "/reservations" reservationHistory` to an
API exposes rows like this, keeping event fields separate from occurrence IDs.

```json
{"id":"7","type":"fulfillment/stock-reserved","revision":1,"payload":{"sku":"A","quantity":3}}
```

The PostgreSQL outbox is the retained `stream_events` table plus
`stream_pending`. The [receipt writer](src/host/postgres/concurrency.rs)
batches the selected emissions after winning the state fence and receipt
insert. Each occurrence keeps its instance, step and original one-based
emission position, including gaps for unsubscribed events. Two equal payloads
remain separate. A receipt retry returns its original decision. An outbox
failure rolls back the state and receipt. A rejected decision publishes
nothing. A later abort in the same workflow transaction also discards the
reservation fact. Compensation in a subsequent transaction leaves previously
committed facts intact. Unsubscribed commands incur no additional SQL.

A stream GET returns one ordered JSON array from a single PostgreSQL
statement. The host buffers about 64 KiB plus one event at a time and
streams larger histories on demand. The read holds a pool connection and
a statement snapshot while streaming. Slow readers can occupy connections,
and the work per full read grows with retained history. Replay preserves
receipts. An occurrence ID orders the observed set but cannot serve as a
commit watermark because older IDs can commit later.

A failure before headers returns `repositoryUnavailable`. A later failure
aborts the body. Consumers must discard incomplete arrays and retry the
whole read. The 20,000-row limit for in-memory projection inputs does
not apply to stream receipts.

The same worker, pending set, replay, GET and controls apply to both sources.
The pending set tolerates late commits without advancing a global sequence
cursor. Delivery to the local occurrence collection is idempotent. There is
no broker relay, external exactly-once guarantee, event-sourced reconstruction,
or backfill of historical decisions. Only subscribed publications from the
pinned PostgreSQL writer are retained. Direct SQL updates use image streams.

The C# [receipt adapter](../src/adapters/Cohesive.Adapters.Postgres/PostgresTransitionReceipts.cs)
and [entity outbox](../src/adapters/Cohesive.Adapters.Postgres/PostgresEntityOutbox.cs)
also commit publication with state and receipts. C# protects a sequence
cursor with a writer gate and supports separate process handoff. Here the
local transaction owns publication even in a workflow. The PostgreSQL
prototype has no configurable outbox byte budget. The C# [Cosmos adapter](../src/adapters/Cohesive.Adapters.Cosmos/CosmosEntityOutboxRepository.cs)
requires a partition-local batch. A distributed deployment needs its own
atomic capture and recovery evidence before it can advertise this capability.

### Existing outboxes and independent subscribers

A warehouse may already publish every change of a picking line. In that
case the infrastructure binds the line entity to a retained PostgreSQL
feed. The [application](../lean/Examples/Reassignment.lean) keeps the
same `changes` projection and GET whether updates come from a local
trigger or this external producer.

```lean
def warehouseFeed := postgres.outbox Line {
  table := "warehouse_line_events"
  identity := "event_id"
  before := "previous_line"
  after := "current_line"
}

def archive := reviews.subscribe "warehouse/archive" 1

def storage := { published.infrastructure with
  outboxes? := some [warehouseFeed]
  streamStores? := some [
    { view := reviews, control? := some "/reviews" },
    { view := archive, control? := some "/archive" }] }
```

The unnamed subscription inherits the stream identity. A named subscription
has its own exact target, control row, progress and delivered membership.
HTTP routes belong to the application. A stream can have subscribers with
no public GET. The warehouse owns capture and indefinite retention. Its
log must be a logged public table with a positive, immutable bigint primary
key and nullable JSONB before and after images. Event IDs may have gaps.
No row observer is installed for this stream. Use the serial writer
contract for commit ordering. The host assumes complete immutable images,
stable identifiers, and exclusive schema administration during operation.

The [reader](src/host/postgres/retained.rs) examines up to 64 unseen rows
in ID order. It applies the same SQL projector as local capture. Inserts,
deletes and unchanged keys advance only the subscriber's seen set. Bad
update fields abort the batch. The checkpoint, selected facts and delivered
membership commit together. Rollback keeps the facts eligible for retry.
Replay clears only that subscriber's seen set under the pause barrier. The
GET remains available and retains the producer's ID. This uses more space
and may scan old rows when idle. It tolerates concurrent commits below an
already delivered ID. The C# native outbox instead gates cursor allocation
through commit. An external writer supplies no such gate. The Cosmos
partition-local protocol also cannot supply this PostgreSQL contract.

### Inherited page inboxes

An index may already have a subscriber that computes dirty page keys.
Bind that subscriber directly to the query input it covers.

```lean
def indexSubscriber := postgres.inbox {
  poll := "index_warehouse_line_events"
  table := "pick_dirty"
  key := "location"
}

def indexed := { published.infrastructure with
  incrementalPages? := some {
    inboxes? := some [indexSubscriber Line]
    control? := some "/warehouse-consumers/search" } }
```

The index can run before reviews are installed. It needs no outbox
declaration. Conversely, reviews can read the log without a queue,
page publication or search connection. Combining the two preserves
the same inbox pin and receipts. Each binding replaces only its own
kind of local capture for the exact source revision. An outbox must
serve an update stream. A page inbox must cover a publication input.
Read tables, logs and queues must be physically distinct.

The C# PostgreSQL outbox separates reading from acknowledgement. The
Cosmos event inbox scopes deduplication to the consumer. Here the existing
index function owns deduplication and the queue contains page keys,
so this adapter cannot accept arbitrary event messages.

The inherited warehouse supplies a trusted invoker-rights
zero-argument PostgreSQL function returning void and a dedicated single-key
text queue. Only trusted administrators should select this routine or
have schema creation privileges in public. It runs with the host role and
transaction-local search path. The function owns the existing receipts and
computes affected page keys at source time. The host drains keys into the
durable page epoch in that transaction before contacting Elasticsearch.
This preserves search progress independently of reviews. The compiler
retains trigger-based impact for other tables and the truncate fence.
The publisher assumes every affected key is already enrolled by the page
owner. The live adapter verifies schema and routine signatures, not the
producer's completeness or the routine's semantics.

The former nested `retainedUpdates … pages?` artifact is incompatible.
Re-export from Lean and compare the old and new pins offline. Move each
queue to `pageInboxes`, retaining the same subject, routine, table and key.
Keep `outboxes` only for stream readers and check that identity, before
and after still name the same columns. Never reset receipts or re-seed
the live database to change these pins.

On upgrade run `changes.sql` offline even for prior unnamed subscriptions.
It preserves pending entries and membership while adding subscriber keys.
The caller of a local capture trigger needs SELECT on the deployment pin
to resolve fan-out. Establish an inherited page inbox via `impact.sql`
before admitting a new review subscriber. The handoff retires only the
SDK's own redundant row invalidation trigger. Adding reviews to that
prepared deployment needs only the new pin and `changes.sql`. Preserve
the source log, producer trigger, index function, queue and receipts.
A new external subscriber reads all retained history. For new local
subscriptions request replay explicitly to enroll prior occurrences.

### Compiler-derived page impact

Set `incrementalPages? := some {}` to compile the inverse paths separately
from streams. The optional control prefix enables pause and resume.
The [physical compiler](src/plan/query/impact.rs) reads the admitted query
tree, following direct parameter equalities, projections and correlated
bindings. Inspect `pageImpact` in the storage qualification or deployment
pin. Each external table has one route.

| Route | Evidence and action |
| --- | --- |
| direct | A mandatory leading equality binds a stored column to the page argument. Dirty both image values. |
| through | A page-filtered owner supplies its single stored key through mandatory equalities. Look up both child images through that owner. |
| all | An unproven or inconsistent owner scan, repeated non-owner scan, unknown origin or unsupported dependency retains the bounded full refresh. |

For picking, stock and assignment edits invalidate both image locations.
Each occurrence of the assignment source must prove the same page binding.
PostgreSQL runs the AFTER trigger `cohesive_enroll` before
`cohesive_invalidate` by name. Keep that ordering so a first assignment
can dirty its newly enrolled key. Retain old keys to publish empty pages.
The line order flows through the order filter to the assignment key.
A quantity edit can change eligibility without moving the line. The separate `entityImpact` pin routes each ledger root by its declared
identity. A root outside the query has no page effect. A contributing
root without an identity proof uses the broad watermark, as does
truncation. The PostgreSQL adapter maps the logical selector to each
image's physical key after choosing the root. It serializes the lookup
with owner changes before reading the inverse relationship. The worker still
needs a quiet interval to commit.

### Source capabilities and precision

See [source requirements](../lean/design/PageSources.md) for the portable
contract and where the PostgreSQL interpreter discharges it.
`readScaled` binds an integral field to a precise nullable bigint with
a widened whole-value fallback. It selects the generated
`postgres-serial/15+scaled-read/1` profile. Unscaled declarations retain
the original profile. The runtime checks the keys, both physical types
and the storage pin. The source owner installs and tests writer
synchronization and conversion separately. This is a read mapping,
not authorization to issue writes.

### Page-local PostgreSQL reads

The [snapshot compiler](src/plan/query/tables.rs) derives restrictions
from the catalog query independently of publication. Ordinary reads,
transactional reads and publication use the same acquisition plan. Only
invalidation needs the declared enrollment source. With one text argument,
the compiler can share a filtered external owner across multiple lookups
using one materialized CTE. This
requires a proof for **every** source, including the ledger. A ledger
lookup must constrain its identity and includes the configured partition
components. A through lookup joins on the owner's single stored key.
Source keys must be unique as declared. All branches share one statement
snapshot, retain key or ordinal ordering and use the same 20,000-row
guard. The limit applies across the candidate rows for one page, before
ranking. Without a complete proof the original snapshot limit still
applies to the entire query input.

Index the owner by page, child references under binary collation and
the ledger by root, route and key. A bounded result alone does not
guarantee a bounded physical scan. The provider still chooses its plan.

C# PostgreSQL WatchThrough requires immutable parents. Here the correlated
argument chain proves the child lookup, while a separate proof on every
owner occurrence permits direct invalidation on mutable owner writes.
Existing installations must compare `pageImpact` and migrate the pin and
triggers offline before starting the new runtime.

A latest-image feed cannot supply both sides of a move. A Cosmos full
fidelity reader or logical replication would need independent delivery
and checkpoint qualification before use.

### Installation

Fresh seed installs the selected scripts. For an offline upgrade from
the original cutover, stop writers and hosts, compare the old and new
pins and preserve the existing generation, alias, counters and ledgers.
Install [impact.sql](src/host/postgres/impact.sql) for `pageImpact` and
[changes.sql](src/host/postgres/changes.sql) for `changeStreams`, `externalStreams` or `eventStreams` after
pinning. Each installation is repeatable against the same pin. Writers
need access to the captured columns, the parent lookup, page counters
and keys, and insert and sequence privileges for retained events and
pending IDs. Startup checks the trigger bindings against the pin.

The qualification starts from the two-store cutover checkpoint. The
superseded experimental Reassignment pin and its review tables have no
automatic conversion. Treat stream redefinition, removal or reordering
as a separate offline migration. Never reuse old receipts with a new
projection by changing the pin alone.
