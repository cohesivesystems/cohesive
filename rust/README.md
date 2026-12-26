# Lean applications on the Rust host

[Prototype #700](https://github.com/cohesivesystems/cohesive/issues/700) builds
on the Lean semantics from #687. Start with the [examples](../lean/Examples/README.md)
or [architecture](../docs/architecture/lean-rust.md). The [C# parity matrix](../lean/PARITY.md)
records target-specific limits and the [roadmap](../lean/ROADMAP.md) describes
the next checks. The generic Rust host runs without .NET,
Azure or application-specific Rust code. The [standalone G0 example](examples/fulfillment/)
uses Lean-defined imports, HTTP routes and PostgreSQL process-step receipts.
See the [Rust engineering notes](QUALITY.md) for build profiles, command
handling and reproducible performance checks.
To inspect or run a [pure row computation](../lean/design/Interactions.md#run-a-computation-without-a-channel)
without a database, export it with `cohesive computation ENTRY FILE` and
use `cohesive-runtime computation FILE explain` or pipe one row to
`cohesive-runtime computation FILE eval`. For a [keyed scan](../lean/design/Interactions.md#accumulate-state-by-key)
use `cohesive-runtime computation FILE step` with an input and the previous
checkpoint for its key. Durable flows keep that checkpoint in PostgreSQL.
For [event-time windows](../lean/design/Interactions.md#window-a-scan-by-event-time)
use `cohesive-runtime computation FILE timeline` with an array of distinct
inputs and explicit watermark advances. The [PostgreSQL host](RECOVERY.md#advance-an-event-time-watermark)
commits progress and state eviction atomically for each subscriber.

For a [multiparty conversation](RECOVERY.md#run-a-durable-conversation),
compile a Lean deployment with `cohesive protocol ENTRY FILE`. The Rust
host serializes competing decisions and reconstructs each participant’s
available actions and messages on SQLite or PostgreSQL.
[Independent participants](RECOVERY.md#run-a-participant-over-http) can stage
a send offline and synchronize through a role-scoped HTTP exchange.
An [application-owned participant](RECOVERY.md#commit-an-offer-and-schedule-review)
can commit its inbox, private command decisions and workflow admissions
in one local PostgreSQL transaction.

For an ordered collection with optional lookups, compile a
[rooted mapping](../lean/design/Storage.md#map-one-finite-snapshot) with
`cohesive mapping ENTRY FILE`. The command `cohesive-runtime mapping FILE`
reads one complete JSON snapshot per line. For [paged PostgreSQL publication](../lean/design/Storage.md#publish-a-rooted-projection-in-postgresql),
use `mapping-backfill` to prepare, rebuild and read a named view.
Inspect [recovery progress](../lean/design/Storage.md#inspect-and-resume-an-interrupted-build)
with `mapping-backfill FILE status NAME`. Reissue `build NAME SIZE` on
stable inputs to resume a private generation from its committed cursor.
The [provider schedule](../lean/design/Storage.md#batching-and-concurrent-reads)
batches ready tables and can overlap independent MongoDB reads with
`concurrentReads`. Inspect `rounds` with `mapping-backfill FILE explain`.
For [incremental maintenance](../lean/design/Storage.md#refresh-a-published-rooted-projection),
`mapping-backfill FILE impact` explains a logical change from stdin and
`mapping-backfill FILE apply NAME SIZE` refreshes the affected owners atomically.
For [optional lookup changes](../lean/design/Storage.md#reverse-lookup-changes)
the published index also tracks requests for missing targets. Run `init`
and rebuild legacy lookup views before sending changes.
[Dependency placement](../lean/design/Storage.md#choosing-how-to-find-owners)
can group requests by root or use indexed PostgreSQL references when
the operator guarantees reliable delivery of both owner images. Inspect
candidate queries with `explain` and pinned source inputs with `status`.
The `databases` feature supports [PostgreSQL lookups](../lean/design/Storage.md#combine-postgresql-and-mongodb-lookups)
on roots and children. Null references produce no request or dependency.
Build with `--features mongodb` to [enrich a child collection](../lean/design/Storage.md#enrich-a-child-collection-from-mongodb)
from a separate MongoDB database during a PostgreSQL rebuild or refresh.
For [chained lookups](../lean/design/Storage.md#follow-optional-paths-across-stores),
only matched rows supply downstream keys. The host keeps every requesting root
for refresh, including requests for missing targets.
For [live SQLite mappings](../lean/design/Storage.md#filter-a-lookup-across-sqlite-databases),
use `mapping-explain FILE` to inspect snapshot boundaries and local evaluation,
then `mapping-live FILE` to send one argument object per line. The latter
requires the databases feature. With that feature, use `mapping-serve FILE`
to [serve the declared GET](../lean/design/Storage.md#publish-a-paged-get)
over the same read-only drivers. For [single-row edits](../lean/design/Storage.md#update-one-existing-row)
use a separate `mapping-update` artifact and a writable file binding. [Cursor GETs](../lean/design/Storage.md#cursor-gets)
require a signing key. See [relational pagination](../lean/design/Storage.md#relational-pagination)
for ordered windows and placement limits. For live PostgreSQL data, see
[ranked picking](../lean/design/Storage.md#read-a-ranked-page-from-live-tables).

To compute a complete relation or ordered prefix per typed key without an HTTP
route, use [keyed materializations](../lean/design/Storage.md#materialize-a-relation-per-key).
With the databases feature, run `cohesive keyed Examples/Keyed.lean /tmp/open-lines.cohesive`
from `lean/`. Use `KeyedEvaluator::bind` for a standalone artifact or
`PostgresDeployment::bind_keyed` for a deployment. Both accept evidence from
the snapshot provider. The existing `PageSchedule` can drive either evaluator.
For a deployment with [several publications](../lean/design/Storage.md#typed-keys-and-multiple-publications),
use `bind_materialization(id, revision, observed, online)` on the same deployment
for each result. Call `project_key(partition, json!({"site":"X", "rank":7}), rows)`
with the exact named arguments. A `PageSource<serde_json::Value>` and its
`PageWriter` can pass that object through the shared scheduler. The default
key type remains `String` for existing adapters.

Run the adapter conformance test after `lake build` in `lean/` with
`cargo test --locked --features databases --test keyed -- --ignored` in `rust/`.

To repeat the [worker restart test](src/host/postgres/cutover.rs), use a
fresh **disposable** PostgreSQL 17 database and Elasticsearch 9.0.3 instance.
It creates tables and three indexes, restarts without a router, holds one
publication lease across a move, checks independent progress and disables
one capture trigger to verify restart refusal. Set `KEYED_POSTGRES` to the database
URL and `KEYED_ELASTIC_PORT` to the loopback port. From `rust/` run

```sh
export KEYED_WORKER="$(mktemp)"
(cd ../lean && lake env lean Tests/Keyed.lean) |
  jq -c 'select(.infrastructure.keyedPublications != null)' > "$KEYED_WORKER"
cargo test --locked --features databases --lib live_keyed_worker -- --ignored
```

With `--features databases`, both `cohesive` and `cohesive-runtime` accept
`seed DEPLOYMENT FILE`, [`import DEPLOYMENT FILE`](examples/fulfillment/README.md#write-to-an-installed-store),
[`recommend-indexes DEPLOYMENT [OBSERVATIONS]`](../lean/design/Storage.md#review-missing-indexes-before-deployment),
`prepare-indexes DEPLOYMENT`, `inspect-infra DEPLOYMENT` and `serve DEPLOYMENT`.
Index recommendations use the compiled deployment offline. Provisioning and
live schema inspection remain separate commands.
See the [fresh-store example](examples/fulfillment/README.md#run-the-service)
for resource names and the offline setup gate.

See [transactional query materialization](PUBLICATION.md) for a persisted GET backed by a PostgreSQL trigger and the operator repair command.

## Runtime layout

| Module | Responsibility |
| --- | --- |
| [plan](src/plan/mod.rs) | Decode the envelope, check its digest and prepare one immutable revision |
| [codec](src/plan/codec.rs) | Generated Serde types for digest envelopes, manifests, capabilities, applications, modules, endpoints, operations, schemas, expressions, queries, runtime envelopes and host-only workflows, schedules and journals |
| [model](src/plan/model.rs) and [expressions](src/plan/expressions.rs) | Resolve wire types and field slots, then evaluate expressions |
| [entities](src/plan/entities.rs) and [reads](src/plan/reads.rs) | Resolve partitioned identities, link references and prepare the projected GET result |
| [validation](src/plan/validation.rs) and [transitions](src/plan/transitions.rs) | Validate inputs and interpret decisions against snapshots |
| [host](src/host/mod.rs) and [HTTP](src/host/http.rs) | Publish revisions, own in-memory rows and commit under a per-key lock |
| [TypeScript](src/plan/typescript.rs) and [Wasm](src/wasm.rs) | Generate bindings and run the shared interpreter locally |
| [cohesive](src/bin/cohesive.rs) and [cohesive-runtime](src/bin/cohesive-runtime.rs) | Build and watch sources, or run an existing artifact |

## Run a catalog query

[Order coverage](../lean/Examples/Queries.lean) exports a single read-only
query. It groups unreleased reservations by SKU, applies a minimum demand,
joins stock and collects the results under each matching order. From an
unpacked SDK with `bin` on PATH, or from `lean/` with the built binaries on PATH,
compile once and send one compact JSON request per line.

```sh
cohesive query Examples/Queries.lean coverage.cohesive
cohesive-runtime query coverage.cohesive west <<'JSON'
{"args":{"orderId":"A","minimum":1},"rows":{"example/order":[{"id":"A","partition":"west","status":"Draft"}],"example/reservation":[{"id":"r1","partition":"west","orderId":"A","sku":"X","quantity":2,"released":false}],"example/inventory":[]}}
JSON
```

The absent inventory item keeps the demand line.

```json
{"rows":[{"id":"A","lines":[{"orderId":"A","sku":"X","units":2,"reservations":1,"stock":null}]}]}
```

The Rust API is `QueryPlan::load(&bytes)` followed by
`plan.execute(partition, request_bytes)`. The caller supplies an authorized
partition separately. The CLI accepts it as an argument for local testing.
Supply exactly the named query arguments and one array per catalog entity,
including empty arrays. Snapshot records use the existing scalar decoder,
including exact enum wire tokens. Only declared row fields are read.
The snapshot is caller-owned. There is no connection to a live application
store or database and no check that these rows were committed together.

### Query artifact and execution contract

The [Lean exporter](../lean/Cohesive/Portable/Query.lean) uses the existing
SHA-256 envelope. The query profile requires `catalog-query`, `ordered-bags`
and `checked-i64` in that order. Trust the artifact producer. The hash
detects changes and supplies `plan.revision()`, without authenticating the
producer. Source locations refer to the export declaration.

- Lean generates [query codecs](../lean/design/Encoding.md#relational-query-projection)
  for the whole logical tree. `Node<F, S>` shares the operator definitions
  between decoding and execution. Admission replaces paths and source
  references with dense column and table indices. The declared result is
  checked against the inferred layout before placement.
- The [loader](src/plan/query/mod.rs) accepts flat scalar source and argument
  shapes. Source refinements and constructed object expressions are unsupported.
  Output rows can contain required, optional and collection-valued records.
- [Admission](src/plan/query/wire.rs) checks source IDs and revisions, column
  types, both join inputs, aggregate selectors, subquery argument shapes and
  the inferred result. Shared expression tags `entity` and `command` denote
  the first and second bindings. Query operands use arrays of field names,
  resolved to slot paths once. Ordinary expressions see row and arguments.
  A join predicate and match projection see the left and right rows.
- [Execution](src/plan/query/eval.rs) preserves scan order and duplicate
  occurrences. Hash grouping emits groups in first-key order. Left joins
  visit candidate pairs in input order. A correlated child runs per parent.
  A missing optional record encodes as JSON null.
- Inputs, literals and scalar arithmetic intermediates must fit signed 64-bit
  integers. Out-of-range scalar operations fail. Lean uses unbounded integers,
  so only compare expressions within this target domain. Sums and floor averages
  accumulate signed 64-bit selectors in 128 bits and check the final result
  before any group filter. An empty global count or sum is zero.
- A semantic error replaces the entire result for that line, for example
  `{"error":{"overflow":"units"}}`, `{"error":{"empty":"low"}}` or
  `{"error":{"cardinality":["line",2]}}`. The process can read the next line.
  Invalid artifacts, malformed requests, target range failures and work-limit
  exhaustion return a diagnostic and stop the CLI.
- One request permits a combined million scoped scan rows, join candidate
  pairs and parent rows entering child bindings. This guards repeated work.
  Input decoding and intermediate rows still materialize in memory. Use
  bounded local fixtures. The memory runner provides no byte limit, HTTP
  route or browser query binding.

For adapter authors, see [SQL construction](SQL.md) for typed statements,
dialect checks and parameter binding.

See [Inspect query placement](PLACEMENT.md) to compare the same artifact
under memory, PostgreSQL and bounded mixed policies before reading any rows.
[Aggregate pushdown](AGGREGATES.md) walks through fulfillment on PostgreSQL and
SQLite, including grouped joins, correlated children and failure ordering.

### Native execution boundary

The packaged SDK can [run order coverage against SQLite or PostgreSQL](DATABASES.md)
using `cohesive-runtime live`. Build with `--features databases` to enable
`SqlxDriver` in a custom host. Both drivers use the planner's statement,
typed parameters and result layout.

A native host can supply a [`QueryDriver`](src/plan/query/live/mod.rs) for
one database domain. Bind the admitted physical plan to the approved pin
once and reuse the reader across invocations. For example, given a
host-owned driver, trusted partition and the two deployment artifacts,

```rust
use cohesive_host::{QueryDriver, QueryLimits, QueryPlan};

async fn coverage(driver: &impl QueryDriver, artifact: &[u8], deployment: &[u8],
                  pin: &str, partition: &str) -> Result<serde_json::Value, String> {
    let query = QueryPlan::load(artifact)?;
    let plan = query.place(Some(deployment))?;
    let reader = plan.live(pin, driver, QueryLimits::default())?;
    reader.execute(partition, br#"{"args":{"orderId":"A","minimum":0}}"#).await
}
```

Use this API on Tokio. The caller supplies only named arguments and an
authorized partition. The driver receives the generated SQL and positional
values after input validation. It owns connection acquisition, execution,
native cancellation and cleanup. Only complete database placements qualify.
The [C# comparison](RELATIONS-PARITY.md) records the ownership decisions.

Default limits are 10,000 top-level and collected rows combined, 8 MiB of
provider JSON and a 10-second timeout for the driver future. A timeout drops
the future. Provider work can outlive that deadline. A single JSON cell can
already be buffered by the engine or driver before its size is checked.
The byte budget covers returned cell contents, excluding protocol overhead.
Successful statements return the same rows or named failures as the local
runner. An aggregate input probe can also return a `workLimit` error.

## Linked applications

Every application uses the same catalog, from [Fleet](../lean/Examples/Fleet.lean)
to [Store](../lean/Examples/Store.lean). Use `Application::load` to inspect
an artifact or generate a client. Use [`Runtime::load`](src/host/runtime.rs)
to host it with shared state. Rebuild old flat artifacts with the current Lean
SDK and regenerate any pinned TypeScript or Wasm bundles. A single
outer digest pins the entire application. The [planner](src/plan/application.rs)
resolves exact symbols to operation indices, verifies shared entity and enum
definitions and prepares workflow command templates. Each root
uses one in-memory index shared by all its operations. The current compiler
needs at least one transition per root. It prepares each transition with
the existing interpreter and checks layout agreement with the first one.

The [generated application codecs](../lean/design/Encoding.md#application-and-operation-projection)
decode shared state separately from each verified operation. The command
cannot override the root layout, seeds or repository. Omit absent optional
command members such as `refinements`. Supplying JSON null for those
members is rejected. The last slot of a decision endpoint is required
and can be null to request the full decision.

| Target | HTTP | JSON Lines request | Successful body |
| --- | --- | --- | --- |
| Initializer | POST literal path | method only | Generated `id` |
| Point query | GET path with `{id}` | method and `id` | Declared projection |
| Transition | POST path with `{id}`, JSON command | method, `id` and `body` | `applied` and `outcome` |
| Full decision | POST with `{id}` and, for declared entities, `{partition}` | — | State, applied flag, emissions, outcome and any reference keys |
| Projected command | Bodyless POST with `{id}` | — | Point read of the committed row |
| Workflow | POST literal path, JSON input | method and `body` containing input | `outcome` and `failed: true` for an authored failure |

The command owns its outcomes independently of HTTP. Enum outcomes use
declaration order. For text commands Lean collects distinct literal outcomes
from guards and terminal returns in order and emits `textOutcomes`.
During plan admission the interpreter resolves each case ID to a wire
token and an index local to the plan. Every HTTP command route supplies
its own table of case IDs and status codes in enum order. The planner
checks completeness and rejects statuses that cannot carry a JSON body.
Two routes can therefore report different statuses for one decision.
Workflow branches depend on whether the command applied. A completed
JSON Lines command returns status 200 for either domain decision. Inspect
`body.applied` and `body.outcome` to distinguish them. Missing rows and
invalid input still return adapter errors.

The `http` tuple carries a response table, empty for non-command routes.
The `decision` tuple adds an optional projection target. The linker checks
the exact revision and root. The runtime rejects embedded HTTP tables on
transitions, ambiguous routes and unknown targets.

HTTP callers may pin `x-cohesive-revision`. JSON Lines callers may pin
`revision` and receive a `status`, `body` and `revision` per line. A stale
pin returns 412 before execution. Workflows, point reads and standard
mutations use the application's fixed partition. A full decision endpoint
on a declared entity exposes a caller-selected partition and the whole row.
There is no authorization check in this local adapter.

[Runtime envelopes](../lean/design/Encoding.md#runtime-request-and-response-envelopes)
come from Lean. Omit `body` on a bodyless method. An explicit `null` counts
as input. Omit an unused `id` or `revision` too, since each must be a string
when present. Duplicate JSON keys at any depth and repeated revision
headers fail before dispatch. Shape validation still reports ordered
JSON Pointer issues, up to 32, with `truncated` set for further issues.

### Handling invocation problems

The host returns a stable `code` alongside the existing human-readable
`error` string. For example, `{"code":"unknownRoute","error":"unknown route"}`
and `{"code":"unknownEntity","error":"unknown entity"}` both have status 404.
Match the code to distinguish them. A business rejection can carry a lone
`code` and remains an operation result.

The [diagnostic contracts](../lean/design/Encoding.md#diagnostics-and-error-contracts)
describe the other response shapes. Regenerate the TypeScript binding and
deploy the matching `runtime.ts` with this host. A pinned invocation problem
throws `RuntimeProblem` with `status`, `code` and `message`. The preview
client's point read and collection submit return `undefined` for a missing
entity. The shared `ProblemCode` type and `problemStatus` table are generated
from Lean. Across a revision change only a matching 412 `revisionMismatch`
problem may be decoded. Values and decisions from a different model are rejected.
`ValidationError` retains the ordered field issues. A named query failure
is available as the thrown error's `cause`.

### Request and reply example

From the repository root with the Lean toolchain, Z3 and Rust on PATH, run
the same [freight calculation](../lean/Examples/Shared/Freight.lean) through
two commit policies. The demo adapter supplies a simulated 270 km reply.
The argument to the Rust executable is delay in milliseconds. Append
`fail` to simulate a domain failure.

```sh
(cd lean && lake build Examples.Freight)
(cd rust && cargo build --locked --example freight)
(cd lean && lake env lean --run Examples/Freight.lean inline) | rust/target/debug/examples/freight 0
(cd lean && lake env lean --run Examples/Freight.lean deferred) | rust/target/debug/examples/freight 500
(cd lean && lake env lean --run Examples/Freight.lean deferred) | rust/target/debug/examples/freight 0 fail
```

| Policy | While waiting | Successful reply | Failure reply |
| --- | --- | --- | --- |
| Inline | No visible change | Insert the stop, price it and publish once if the original version is current | Reject without committing |
| Deferred | New stop and event committed, price pending | Price the matching pending route | Keep the stop and record the problem if the route is still pending |

Both successful runs compute 420,000 mills ($420) using the example tariff.
The delay affects only when the caller receives the answer.

The [native profile](src/plan/interaction.rs) reads a digest envelope around
`transition-request/1`. Its nested application supplies three verified command
plans. Their JSON Lines method names are private links. Do not serve that
nested catalog as a standalone API. The local owner binds exactly one logical
receiver by request ID, revision and schema fingerprint. The demo creates a
fake from the selected demand. A deployed adapter must independently declare
its supported pin.

`start` runs a new invocation. It returns a guard rejection or a request
ticket and any initiating commit. Send the ticket to the bound adapter after
the turn. The opaque reply channel is local to that runtime. `settle` accepts
the ticket plus either an output or a declared error record. A transport
failure leaves the request pending. Identical redelivery returns the recorded
resolution. Conflicting, foreign or malformed replies fail without another
commit. Replaying a receipt does not authorize another event publication.

**Operational boundary.** One owner manages one seeded row and a fixed
lifetime budget of accepted requests. Each accepted request retains its
capture and settlement evidence until the owner is dropped. Exhaustion fails
before publication. State, tickets and receipts do not survive restart.
External delivery, timeout, retries, HTTP hosting, Wasm execution of requests
and durable recovery require further infrastructure support. Ordinary
one-way publications retain their existing browser and native formats.

### Local workflow execution

The native host decodes [Lean workflow definitions](../lean/Cohesive/Portable/WorkflowWire.lean)
as `Process<Flow>`. The [generated process codecs](../lean/design/Encoding.md#workflow-and-process-projection)
also cover scheduled effects. Local admission only accepts the supported
subset and checks the wait policies before publishing any journal entries.

The [process planner](src/plan/application/process.rs) resolves the request
layout, command arguments, predicates, branch IDs and join thresholds once.
A request supplies text, flag or signed 64-bit integer fields. Browser
generation rejects unbounded integers. Before any read or write the host
checks keys and command payloads derived from the initial request, including
compensation. For a row scope, it checks all derived operands on entry,
before executing any commands from that pass.
Conflicting accesses across branches reject the request with 400 if either
one writes the same root and key. Read-only sharing is allowed.

**Bounded row iteration** uses the same access conflict rule as named
branches. Check every potential access before dispatch, including
rejection paths and later batches. Owners may share reads. A write to an
entity accessed by a different owner returns 422 before the pass starts.

The result position identifies an occurrence within this invocation.
By default each position owns its accesses and batches are consecutive.
With [keyed iteration](DATABASES.md#pack-repeated-skus-in-order), equal
keys share ownership and run in result order. Each batch admits the
earliest pending occurrence of each distinct key up to the declared limit.
The scheduler stores positions and a next-batch index per key.
It never changes storage scope or coordinates separate requests.

Each iteration is sequential. Nested parallel work is rejected.
The local host shares eight
extra worker permits with named branches. It processes an admitted batch
in chunks of at most nine rows, so a large limit cannot allocate an
unbounded number of futures or threads. Local operations can run on
scoped threads. Bodies containing catalog observations use asynchronous
polling and the existing database pool.

Finish all admitted rows. Return the first fault by input position,
otherwise the first domain exit by position. In either case skip later
batches. The limit therefore affects which writes may commit on rejection
and is part of the model fingerprint. Provider limits apply per read.
Cancellation of the host invocation has no durable recovery guarantee.

**Named branches** follow their declared join policy.
A branch stops at its first absent row or rejected command. All branches
finish before the host compares the successful count with the `all`, `any`
or `required N` threshold. Branch order is stable by ID. Within each batch
the caller runs one branch and can use scoped threads up to the declared
limit. At most eight extra workers across the process can run at once.
When permits run out, work runs inline. These bounds allow serial execution.
A storage fault drains the current batch, reports the first fault in ID
order and prevents new batches. Authored rejection edges handle only domain
decisions. A workflow cannot atomically roll back multiple commits.

The in-memory profile rejects scheduled continuations, requested recovery,
cancellation policies beyond waiting for completion, winner projections,
retry policies and external effects at load time. See the
[Lean capability summary](../lean/README.md#inspect-process-capabilities).
This profile provides no durable replay, event delivery or implicit authentication.

### Durable keyed iteration

[Resume a packing order](DURABLE.md) on Unix with
`cohesive-runtime resume FILE DIR INSTANCE DEPLOYMENT PINS`.
This target requires `continueAttempt`, `durableAtomicEntity` and a
single keyed loop over a captured scalar query. An activation can commit an inline
batch, persist child requests, start children or resume a registered wait.
A [suspended child](DURABLE.md#suspend-a-child-until-a-scan) retains its slot
until the caller supplies the required activation, clock reading or signal.
See [durable children](DURABLE.md#execute-a-child-per-reservation) for
the delivery protocol. All instances in the directory share a local entity repository.
Use a dedicated directory for each application revision. Sending
[`"compact"`](DURABLE.md#compact-the-application-journal) upgrades that directory
to periodic checkpoints and preserves pending waits and retry evidence.
The host rejects
HTTP and volatile JSON Lines serving for this profile.

### Scheduled process journal

The [PostgreSQL schedule adapter](SCHEDULE.md) adds shared work discovery,
expiring worker leases and deadline polling to this same shipping profile.
[Effect handlers](SCHEDULE.md#generate-handler-interfaces) share a worker
API across scheduled requests, publications, compensation and opt-in
PostgreSQL delivery of named transition events. Generate handlers with
`cohesive effect-types rust|typescript FILE`.

The following commands use the local Unix journal.

On Unix, `cohesive schedule ENTRY FILE.cohesive` and
`cohesive-runtime resume FILE.cohesive DIR INSTANCE` provide a separate
execution target for [shipping](../lean/Examples/README.md#resume-a-shipment-across-restarts).
The [planner](src/plan/schedule.rs) checks the digest, contract identities,
input shape and finite acyclic activation table. Lean selects the next
state, terminal token, branch obligations and tie priority during lowering.
Rust validates supplied observations and follows those edges. A trusted
producer and adapter must agree on the versioned external contracts.

The driver accepts one JSON value on stdin. Use `null` to inspect an
existing instance. To advance it, send a `record` with a stable `id` and
an `action`. After the first start, include the returned top-level
`revision` alongside `record`. IDs use letters, digits, underscore and
hyphen. Instance IDs have a 128-byte limit. Keep one directory per
deployment and one unique instance ID per attempt.

| Action | Accepted observation |
| --- | --- |
| `{"start":{...}}` | Complete typed input including an integer deadline |
| `{"settle":{"case":"...","receipt":"..."}}` | Request settlement with a nonempty opaque receipt on acceptance. Omit the receipt on refusal |
| `"published"` | Adapter confirms publication of the receipt |
| `{"delivered":{"contract":{"id":"...","revision":1},"at":99}}` | Matching notification before the deadline or at equality when delivery wins |
| `{"clock":100}` | Explicit time at or after the deadline |
| `"cancel"` | Cancel an accepted, unfinished request and request cleanup |
| `{"finalize":"..."}` | Report the child result under its declared return or failure case |

Time is supplied in milliseconds from one agreed epoch. The adapter must
order observations, including submitting a winning delivery before a clock
tick at the same instant. Once committed, the first eligible observation
settles the wait. Timeout still drains publication. Cancellation transfers
responsibility to the finalizer. It cannot retract an external publication.
The journal retains delivery IDs for its entire lifetime. Keep it for at
least the declared retention period.

[Lean journal declarations](../lean/Cohesive/Portable/JournalWire.lean)
generate Rust codecs for schedule deliveries, accepted actions and keyed
workflow histories. Schedule callers can omit the first revision and the
receipt on a refusal. The stored journal retains the accepted action,
including an explicit null receipt on refusal. The loaded schedule derives
the current phase from those actions.

The [journal](src/host/journal.rs) requires a private existing directory
on a local filesystem with advisory locking, atomic rename and directory
sync. A cooperating writer locks one instance, verifies its history, replays
from the start and checks the new observation before replacing the file.
Each successful write synchronizes the file and directory before returning
pending work. On contention or an uncertain reply, retry the same record.
Identical duplicates return the latest state. Conflicting reuse fails.
Treat the journal as sensitive. Its checksum detects corruption and provides
no authentication. A crash before rename can leave an ignored temporary file.

Use the stable `pending[].key` for idempotent external dispatch. Delivery
and acknowledgement can be separated by crashes, so downstream systems must
deduplicate retries. This prototype supplies pending work to a trusted local
adapter. It has no background dispatcher, automatic clock, distributed lease,
retention collector or general child-process executor. The HTTP service
continues to reject scheduled effects.

### Database-backed application queries

The [linked query walkthrough](DATABASES.md#serve-a-linked-application)
uses the same catalog plan for POST, JSON Lines, workflow guards and
[typed row actions](DATABASES.md#use-query-rows-in-a-workflow).
The [workflow planner](src/plan/application/process.rs) resolves each use
to a preceding fetch and prepares scalar slots for the row and request.
The interpreter retains the bounded observation across passes. A second
fetch observes a new statement snapshot.

The linked workflow encoding separates `nonempty`, `one` and `forEach`.
Only a loop body can `advance`. A singleton continuation must produce a
workflow outcome. The `forEach` operands are the captured binding, the
iteration policy, the row body and the continuation. The policy is
`"sequential"`, `{"parallel":{"limit":4}}` or
`{"partitioned":{"key":"sku","limit":2}}`. A limit must fit a positive
unsigned 32-bit integer. The linker resolves the direct text column once.
Rebuild earlier `visit` and three-operand `forEach` artifacts
with the matching [Lean SDK](../lean/README.md#group-rows-and-correlate-subqueries).
Bind approved physical pins with `Runtime::with_queries` before serving.
The [C# comparison](RELATIONS-PARITY.md#services-and-processes)
describes scope, consistency and recovery differences.

### Application identity and inspection

From `lean/`, use `cohesive build --framed --browser Examples/Fleet.lean fleet.cohesive`
and `cohesive inspect fleet.cohesive`. The [frame contract](../lean/design/Encoding.md#application-frame-1)
adds a checked root, capability manifest and semantic fingerprint. Only
`revision` pins the exact deployed bytes in generated clients, HTTP calls,
database deployments and durable execution. The semantic fingerprint helps
compare builds across source moves. Existing unframed artifacts retain their
old pins and report a null manifest. Keep using the matching original
artifact when resuming an existing journal.

The [Lean declarations](../lean/Cohesive/Portable/FrameWire.lean) generate
the digest wrapper, frame constants and manifest codec. Rust derives the
required [capabilities](../lean/Cohesive/Portable/Requirements.lean) again
from the payload. The list must match exactly, including order. An unknown
token or a missing, duplicate or unnecessary capability fails admission.

For unframed JSON, `cohesive_host::package(model)?` now returns
`Result<String, String>`. Supply one JSON value without surrounding
whitespace. The encoder borrows its bytes and preserves internal whitespace
and escapes. Call `Application::load` or `QueryPlan::load` to check the model.

New framed builds include `manifest.definitions`. To inspect the direct
dependencies of Store's fulfillment workflow, build Store with `--framed`
and run

```sh
cohesive inspect store.cohesive | jq '.manifest.definitions[]
  | select(.reference.kind == "workflow" and .reference.target.id == "store/fulfill")'
```

The workflow depends on the order summary, reservation, submit and
compensation operations, the result enum and quantity refinement. Editing
the submit guard changes the submit and fulfillment fingerprints. Moving
a route changes only application identity. The [codec generator](../lean/Codegen/Codecs.lean)
projects the Lean contracts into Rust, including the application payload
read by the framing driver. See the
[regeneration and verification steps](../lean/design/Encoding.md#regenerate-and-verify)
when extending the contracts.

The browser packager calls `cohesive preview-data` only for a fully exposed
decision application. It writes revision-pinned `preview.json` for the
sample form with seeds, an optional initializer, fields and enum choices.
The sample page passes the original bytes to Wasm. HTTP-only bundles
contain neither the model nor the sample data.

### Linked application publication

Both adapters use the same dispatch function. Run one per process. The
HTTP development watcher holds one revision across an entire workflow.
The host holds an async read lease while awaiting a database query, with
no entity row lock across the await. `Runtime::publish` and
`Runtime::stdio` are now async. Compatible publication preserves all roots and counters. A changed root
order, schema, seeds, scope or invalid retained row blocks the entire swap.

From the checkout, run `bash rust/browser.sh rust/target/store.cohesive`
after packaging. Store ships only the generated HTTP client and its
TypeScript runtime. A decision endpoint opts into the preview bundle,
which includes the entire artifact and seeds. Preview requires one fully
exposed module with one decision, no workflows, catalog queries or JSON
Lines methods, and at most one point read. A projected decision also
requires a create and the corresponding read. Mixed catalogs fail browser
generation. The native runtime can still serve them.

```ts
import { app, workflowInputs } from "./application.js"

const [min, max] = workflowInputs.fulfill.quantity.bounds.range
const { id } = await app.createOrder(origin)
const result = await app.fulfill(origin, { order: id, sku: "sku1", quantity: 2 })
const current = await app.inventory(origin, "sku1")
```

Refined workflow inputs use the same ordered field bindings and validation
rules as commands. The optional `refinements` object uses `command` for the
request and an empty `state` list. Plain workflows omit it. A bound violation
produces status 422 and field diagnostics before workflow tasks run.
Generated clients expose the bounds and diagnostics by HTTP route name in
`workflowInputs`. The wire value remains a scalar. TypeScript checks its type
and the host enforces the bounds. Browser generation rejects integer ranges
outside the JavaScript safe interval.

See [both transports in use](../lean/Examples/README.md#run-one-catalog-through-two-protocols).

## Collection bindings

[OrderService](../lean/Examples/OrderService.lean) starts with no rows. A
[collection plan](src/plan/collection.rs) links the initializer and the
existing transition to the point read's exact root, fixed scope and result.
The template must satisfy the state rules with a vacant identity. The host
checks the concrete candidate again after supplying an ID. The command shape
must be empty. Only a successful command returns projected fields. Failed
guards return a code. Internal state and emissions stay out of these replies.

From the generated TypeScript module, all three requests use one revision.

```ts
import { app } from "./application.js"

const origin = "http://127.0.0.1:8787"
const { id } = await app.create(origin)
const draft = await app.read(origin, id)
const result = await app.invoke(origin, id)
if (result && "code" in result) console.log(result.code)
```

A missing key yields `undefined` for reads and commands. Wasm previews the
underlying decision on a supplied snapshot. It cannot allocate or persist IDs.
The native adapter allocates decimal IDs under an exclusive index lock, skips
existing keys and retains its counter through compatible publications. Lookups
release the index lock before waiting on the row. There is no retry deduplication,
authentication or persistent storage. Keep this unbounded example on loopback.

## Trace a stock adjustment

Follow [Inventory.lean](../lean/Examples/Inventory.lean) from a command to
its visible result. A request to reserve two units can fail at different stages.

| Stage | Contract | Example |
| --- | --- | --- |
| [Lean export](../lean/Cohesive/Portable/Export.lean) | Check seeds, arithmetic and invariant preservation before emitting the model. | Removing the stock guard allows a negative balance and blocks export. |
| [Plan admission](src/plan/mod.rs) | Verify the bytes and resolve the exact definitions before serving requests. | A query naming a different root revision fails to load. |
| [Command validation](src/plan/validation.rs) | Apply defaults and refinements before acquiring a row lock. | A quantity of 2,147,483,648 is outside the command's signed 32-bit range. HTTP 422 carries field diagnostics. |
| [Domain decision](src/plan/transitions.rs) | Evaluate ordered guards on one snapshot. | Zero is a valid integer but yields `InvalidQuantity`. HTTP 422 carries a decision with `applied: false`. |
| [Commit](src/host/http.rs) | Only the native host replaces the row. | Reserving two of five leaves three. A Wasm preview computes the same candidate without changing storage. |
| [Point read](src/plan/reads.rs) | Select the declared fields from the current row. | With no intervening writes, `GET /inventory/sku1` returns three available units in the fixed west partition. |

In the generated client, catch `ValidationError` for field diagnostics and
inspect `applied` and `outcome` for domain decisions. HTTP status alone
cannot distinguish the two 422 responses. A transport failure can leave
the commit outcome unknown.

For API documentation, run `cargo doc --locked --no-deps --lib` from
`rust/` and open `target/doc/cohesive_host/index.html`. Add
`--document-private-items` to inspect the interpreter and adapter internals.

## Run the sample

With the host-platform SDK archive unpacked, install the Lean version in
`lean-toolchain` via elan and put Z3 on PATH. CI uses `z3-solver==4.13.4.0`.
From the extracted directory run

```sh
export PATH="$PWD/bin:$PATH"
cohesive dev
```

To build both archives from this checkout, use Rust with edition 2024 support
and the same Lean and Z3 tools. From the repository root run

```sh
bash rust/package.sh
cd lean
export PATH="$PWD/../rust/target/release:$PATH"
cohesive dev
```

Try these requests from another terminal. The revision appears in
`x-cohesive-revision`. The first activation returns the previous label
`pending` followed by `activated`, even though the new label is `active`.

```sh
curl -i -H 'Content-Type: application/json' -d '{"ExpectedBlockers":0}' http://127.0.0.1:8787/drivers/ready/activate
curl -i -H 'Content-Type: application/json' -d '{"ExpectedBlockers":1}' http://127.0.0.1:8787/drivers/blocked/activate
```

The second request returns 422. To see a compatible edit, insert
`require cmd.ExpectedBlockers <= 0 else "stale";` before the existing guards
in `Examples/Fleet.lean`. Repeat the second request for 409. Repeating the first still
returns `already-active`. Undo the edit, then remove the zero-blocker guard.
The compiler prints the violating state, command and candidate. That revision
cannot replace the current one. Restore the guard before building.

```sh
cohesive verify
lake env lean --run Examples/Fleet.lean check
cohesive build Examples/Fleet.lean fleet.cohesive
COHESIVE_ADDR=127.0.0.1:8788 cohesive-runtime run fleet.cohesive
```

The default entry and output are `Examples/Fleet.lean` and `fleet.cohesive`. The
standalone service archive contains only `cohesive-runtime` and the artifact.
Unpack it on the same OS and architecture and run
`./cohesive-runtime run fleet.cohesive`. The process starts with the declared
seeds every time. Keep the sample on loopback. It has no authentication.

## Try an enum transition

[Orders.lean](../lean/Examples/Orders.lean) is a one-transition schema example. It adds
an expected-status check to the Aspire-first draft submission rule so both
input and state exercise the same enum. It has no stock or reservation effects.
From `lean/` with the CLI and solver on PATH run

```sh
cohesive build Examples/Orders.lean orders.cohesive
cohesive types orders.cohesive
cohesive-runtime run orders.cohesive
```

```sh
curl -i -H 'Content-Type: application/json' -d '{"expected":"Draft"}' http://127.0.0.1:8787/orders/example/submit
```

The first request returns Submitted. Repeating it returns the stale rejection.
A lowercase `draft` or a numeric position is an invalid wire value. Use
`cohesive dev Examples/Orders.lean` for live edits. A change to any enum used by
retained state blocks publication, even when the initial seed still decodes.
The current policy requires an explicit restart, which loses in-memory state.

Enum applications without validation or collections use IR v2. Its `enums` catalog binds each ID to
one revision with unique case IDs and JSON strings. Fields reference the ID.
Literal expressions carry the ID and case ID. Preparation checks both and
resolves the wire code once. The generated TypeScript `EnumValues` maps IDs
to unions of accepted JSON strings. Driver now uses v4 signed 32-bit blocker refinements. Version numbers 1 through 7 describe embedded transition encodings.
The application catalog is required for all of them. Run `bash rust/browser.sh
rust/target/orders.cohesive` after packaging to select the order example for
the static demo. Run the script without arguments to restore the Driver demo
before running the browser suite.

## Partitioned entities

Run `cohesive dev Examples/Fulfillment.lean` from the Lean project directory
or the SDK root. Try the same local reservation ID in two partitions.

```sh
for partition in west east west; do
  curl -i -H 'Content-Type: application/json' -d '{"reason":"OrderCancelled"}' \
    "http://127.0.0.1:8787/partitions/$partition/reservations/r1/mark-released"
done
```

The first two calls return HTTP 200 with `Marked` and one event each.
The third returns HTTP 409 with `AlreadyMarked` and an empty event list.
A missing reason or an internal case ID such as `cancelled` returns HTTP 422.
This example sets one reservation's release flag. It performs no stock
update or order lookup. The caller-selected partition identifies a row.
Production deployments would need separate authorization.

Explicit entity declarations use the domain catalog introduced in IR v5. [Plan preparation](src/plan/entities.rs)
resolves the root from `domain.entities`, then checks reference target IDs,
revisions, field types and selector positions. Each identity and partition
value must be a nonempty ASCII token containing only letters, digits,
underscores or hyphens. The same restriction applies to referenced IDs.
Reload requires compatible root and target definitions, including enum
wire codes. The in-memory host indexes rows by partition and local ID
within the active entity. Legacy models retain their string keys.

IR v6 adds `outputs.event` (an ordered field shape) and `outputs.outcome`
(an enum ID) to either key model. The command keeps the existing input
contract. Event expressions are ordered name/expression pairs, evaluated
against the original snapshot and normalized command. Each return, guard
rejection and HTTP mapping names a stable case ID in the outcome schema.
[Admission](src/plan/transitions.rs) checks every branch and requires one
response per declared case in order. The decision uses the catalog's JSON
token. Earlier formats continue to use text emissions and outcomes.

The `named-events` capability replaces the anonymous `outputs.event` layout
on a command with `outputs.events`, a list of exact reference and field-layout
pairs. The [admission pass](src/plan/transitions.rs) checks the selected
reference and each expression before executing any branch. Indexed frames
pin each event's payload and referenced enums. Producers depend on those pins.
The application revision identifies the artifact used to interpret a decision.

[Examples/Events.lean](../lean/Examples/Events.lean) exposes the same transition
as the fulfillment worker. Its generated TypeScript `Event` is a union. For
the last three units the ordered `emissions` array is

```json
[
  {"type":"fulfillment/stock-reserved","revision":1,"payload":{"sku":"sku1","quantity":3}},
  {"type":"fulfillment/stock-depleted","revision":1,"payload":{"sku":"sku1"}}
]
```

Narrow on `event.type` to access `event.payload.quantity` on reservations.
A Wasm preview computes the same intents locally. The PostgreSQL adapter
saves them in the decision receipt with the state change. Replaying the same
occurrence returns that decision. No adapter publishes these facts externally.

Build the browser bundle with `bash rust/browser.sh rust/target/fulfillment.cohesive`
from the repository root. The generated TypeScript exports `Command`, `Event`,
`Outcome`, `domain`, `Key` and `References`. Given a same-origin host, a caller can use

```ts
import { app, type Key } from "./application.js";

const key: Key = { partition: "west", id: "r1" };
const result = await app.invoke(location.origin, key, { reason: "OrderCancelled" });
for (const event of result.emissions) console.log(event.sku, event.quantity, event.reason);
console.log(result.references.sku); // example/inventory, revision 4, west, sku1
```

Both native decisions and local previews project reference keys from the
resulting row. A key includes the entity ID, revision, partition and local ID.
Cross-entity queries and referential integrity checks are outside this slice.

## Checked stock adjustments

Start `cohesive dev Examples/Inventory.lean` and send the
[reserve and release requests](../lean/Examples/README.md#reserve-and-compensate).
The inventory host exposes one POST at `/partitions/{partition}/inventory/{id}/adjust`.
The `change` field selects the branch on a single locked row.

`GET /inventory/sku1` reads the same row in the fixed `west` partition.
Expect `{"sku":"sku1","available":5}` initially and three after reserving two.
A missing valid ID returns 404. Query parameters cannot choose the partition.
GET and POST may share a URL. The method selects the handler. Per-key
reader-writer locks keep snapshots stable during serialization and allow
concurrent readers. Writers wait for those readers. The read is advisory. The reserve guard always checks current stock again.
This example exposes adjustment across partitions for testing. It has no IAM.

[PointRead](../lean/Cohesive/Portable/IR.lean) associates a result shape with
typed source paths. Each entity module registers its queries once. A GET
endpoint binds the exact query revision and uses the application's partition.
The [planner](src/plan/reads.rs) checks the root revision and resolves
columns to slots. Lean generates the point read codec, including the exact
owner revision and ordered output aliases.

For applications with a read, the generated TypeScript client exposes
`app.read(origin, id, signal?)`. It returns the projected row or `undefined` for
a missing entity. A stale revision throws. No Wasm initialization is required.

| Condition | HTTP | Result |
| --- | --- | --- |
| Missing or malformed input, including a quantity outside signed 32-bit bounds | 422 | Validation issues |
| Nonpositive quantity | 422 | `InvalidQuantity` |
| Reserve exceeds available stock | 409 | `InsufficientStock` |
| Release would exceed 2,147,483,647 | 409 | `CapacityExceeded` |
| Applied change | 200 | `Reserved` or `Released` |

IR v7 enables `add` and `sub` in transition guards and bodies. The compiler
checks [every evaluated intermediate](../lean/Cohesive/Portable/Arithmetic.lean)
over the admitted input and state domain, including computations in events.
The [shared evaluator](src/plan/expressions.rs) uses checked signed 64-bit
operations in both native Rust and Wasm. If a malformed producer supplies an
overflowing computation despite the verification marker, the host returns
HTTP 500 and discards the entire candidate and its events. Preview reports
an error. Arithmetic in input predicates and invariants fails plan preparation.

Build the browser client with `bash rust/browser.sh rust/target/inventory.cohesive`.
The TypeScript transport requires safe JavaScript integers on input and output.
Every stock quantity and resulting balance in this example fits that range.

## Validate a stock command

[Stock.lean](../lean/Examples/Stock.lean) reuses the named schemas `Quantity` and
`ShortNote` across state and command fields. The only additional input rules
are interval ordering and recipient count. From `lean/`
run `cohesive dev Examples/Stock.lean` with the CLI and Z3 on PATH. In another terminal
try a reversed interval and a missing name.

```sh
curl -i -H 'Content-Type: application/json' \
  -d '{"low":5,"high":2,"notify":[{}]}' http://127.0.0.1:8787/stock/ready/limits
```

The host returns HTTP 422 with this body.

```json
{
  "errors": [
    {"path":"/notify/0/name","code":"required","message":"missing field 'name'"},
    {"path":"/high","code":"limits.order","message":"High must be at least low."}
  ],
  "truncated":false
}
```

Try `{"low":1,"high":2,"notify":[{"name":"Jo"}]}`. The command applies
and emits the empty string. Explicit `"note":null` emits `"none"`. Omission
and null each require their own typed scalar default. Both defaults still
pass through the rules. The same valid command at `/stock/locked/limits`
returns a 409 decision with outcome `locked`.

[Named scalar refinements](../lean/README.md#named-schemas-and-command-validation)
use IR v4. Its `refinements.schemas` array is sorted by ID. Each entry
contains a revision, code, message and either integer range or text length.
The ordered `refinements.state` and `refinements.command` bindings pair field
names with IDs. A definition is stored once and participates in the model
digest. Preparation rejects unresolved IDs, duplicate bindings and
incompatible base kinds. The runtime checks initial rows, browser snapshots
and candidate states against their refinements and the explicit invariant.
Changing a retained state's binding or definition requires an explicit
restart. This in-memory adapter discards data on restart.

Applications with defaults, input rules or command collections and no named
refinements use IR v3.
[Plan preparation](src/plan/validation.rs) resolves field names to slots,
checks default types and unique triggers, and checks each predicate against
the command alone. The pair of field and code identifies each rule in a
revision. The target accepts one level of record arrays in commands. The
interpreter can check their shape and count. Reading an array in a transition
expression is unsupported. Size bounds are inclusive unsigned 32-bit values.
Text length counts UTF-16 code units.

* Malformed JSON returns 400. Extra object keys are ignored. For v3 through v7, decoding
  failures and failed rules return 422 before locking the entity. Fields are
  visited in schema order and elements in index order. Named rules run in field order,
  followed by explicit input rules in declaration order. Predicates with undecodable inputs are skipped.
  Responses contain up to 32 diagnostics with escaped JSON Pointer paths.
  The empty path indicates the whole input. Additional failures set `truncated`.
* A domain rejection remains a decision with `applied: false`, even if a
  declared outcome also uses HTTP 422. Older v1 and v2 applications keep
  their original HTTP 400 response for malformed commands.
* Build the sample browser with `bash rust/browser.sh rust/target/stock.cohesive`
  from the repository root after packaging. The generated `Command` type
  references `RefinedValues`, which maps each ID to its wire type. The exported
  `refinements` metadata supplies limits and messages to the generated number
  and text controls. Edit the JSON directly to supply null, omit fields or
  change recipients. TypeScript generation rejects integer bounds or revisions
  outside the safe JavaScript range. The local validator accepts unknown JSON
  data without requiring a state snapshot. A successful result narrows
  `note` to a required string. Preview and HTTP submission independently
  enforce validation and surface structured failures as `ValidationError`
  with an `issues` property.

```ts
const result = local.validate({ low: 1, high: 2, notify: [{ name: "Jo" }] });
if (result.valid) {
  console.log(result.value.note.length);
} else {
  for (const { path, code, message } of result.errors) console.log(path, code, message);
}
```

The browser can provide early feedback. The native host rechecks the exact
revision against its own state. [Follow-up #717](https://github.com/cohesivesystems/cohesive/issues/717)
covers richer forms, OpenAPI projections and checks that need other records.

## Browser and TypeScript

[Browser integration #708](https://github.com/cohesivesystems/cohesive/issues/708)
has two independent entry points. The generated TypeScript client can submit
commands over HTTP without loading WebAssembly. For local evaluation, a browser
or worker loads the same verified artifact into a WebAssembly build of the
Rust interpreter. A preview takes a caller-owned snapshot, returns a candidate
and ordered emissions, and has no storage or delivery authority.

After building the sample with `bash rust/package.sh`, run these commands at
the repository root with the workspace TypeScript compiler installed. Set
`TSC` to another path to the same compiler if needed.

```sh
rustup target add wasm32-unknown-unknown
bash rust/browser.sh rust/target/fleet.cohesive
python3 -m http.server 8080 --bind 127.0.0.1 --directory rust/target/browser
```

Open [the preview](http://127.0.0.1:8080/) to select a seed, edit the state
or command, and inspect the local decision. The browser archive
`rust/target/cohesive-browser.tar.gz` includes the static page, interpreter,
artifact, generated ESM, TypeScript sources and declarations. Only distribute
artifacts whose entire model, including seeds and rules, is safe to disclose.
For a server-only model, deploy just `application.js`, `runtime.js` and their
type declarations.

```ts
import { app, type State, type Command } from "./application.js";

const snapshot: State = { Active: false, RemainingBlockers: 0, Label: "pending" };
const command: Command = { ExpectedBlockers: 0 };
const bytes = async (path: string) => (await fetch(path)).arrayBuffer();
const local = await app.load(await bytes("./cohesive.wasm"), await bytes("./application.cohesive"));
const candidate = local.preview(snapshot, command);

// Explicit user action, with the API mounted on the same origin
const committed = await app.invoke(location.origin, "ready", command);
```

For repeated local previews, pin the before-state once and send only commands.

```ts
const handle = local.pin(snapshot);
try {
  const full = handle.preview(command);
  const { changes, ...decision } = handle.previewDelta(command);
  const rebuilt = { ...decision, after: { ...snapshot, ...changes } };
} finally {
  handle.dispose();
}
```

Both calls evaluate against the same immutable row, including after a successful
decision. Keep the original typed state unchanged when rebuilding. The delta
contains only changed top-level values and preserves outcome, emissions and
reference keys. A rejection has empty changes. To preview a different version,
pin the new state and dispose the old handle. Dropping a JS handle alone leaves
the row allocated until the instance is collected. Disposal is idempotent in
TypeScript. It releases the row for reuse without shrinking Wasm linear memory.
One instance accepts up to 1,024 live handles and 64 MiB total of encoded
snapshot input. These limits bound retained inputs. Actual heap usage
also includes row storage, the model, its layout and the mailbox.

The delta path stages only the writes selected by the transition. Guards,
assignments, branches and emissions read the original snapshot. Once expression
evaluation finishes, the interpreter swaps the writes into the exclusively
borrowed row to validate the candidate and resolve its references. It restores
the old values in reverse order before returning, including on validation or
encoding errors. Repeated assignments that restore the original value produce
no change. This saves copies of untouched fields, but a transition writing
most fields may spend more on the write log than a full copy. Full previews
and native commits still materialize the candidate row.

Each handle closes over one revision-checked instance. At the raw ABI level
`pin_v1` reads a JSON state and returns an instance-local numeric ID.
`resident_v1(id)` and `delta_v1(id)` read a JSON command. `dispose_v1(id)`
takes no payload. Never transfer IDs between instances. Successful reloads
invalidate all IDs, while failed loads leave them usable. After a trap,
discard the instance and all its handles.

### Generated preview codec

JSON is the default. Opt into binary deltas when repeatedly previewing
the same loaded model.

```ts
const local = await app.load(wasm, artifact, { binary: true });
```

The first `previewDelta` requests a versioned layout from `codec_v1()`.
[Lean](../lean/Cohesive/Portable/RuntimeWire.lean) defines the layout,
scalar encodings and delta contract. Rust derives one layout per admitted
plan and shares it across handles. TypeScript checks the revision, protocol
version, names, kinds and ordinal tables before compiling the readers and
writers. No dynamic source evaluation or application-specific Wasm is
required. Never persist these bytes or forward them to another model.

For supported commands, `binary_delta_v1(id)` takes only field values.
Guests with resident JSON but no binary exports, unsupported shapes such
as nested collections or named event families, omitted defaults and structural
errors use JSON. This preserves each event's identity, revision and payload.
A corrupt binary reply fails the call. It is never retried as JSON.
Pinning, validation, full previews and HTTP still use JSON. With a guest
predating `pin_v1`, keep using `local.preview(snapshot, command)`.

The v1 codec uses little-endian numbers, one-byte flags, u16 enum positions,
UTF-8 strings prefixed by u32 byte counts and exactly representable safe
integers in eight-byte binary64 slots. The reply starts with a rejection
or acceptance byte (0 or 1), u16 outcome and u16 change count. Each change
contains an ascending u16 field position and value. A u32 event count
precedes text or ordered record values. An emitted empty record occupies one
zero byte so the payload bounds the event count. Nonempty reference contracts use a
final JSON address map. Tag 2 carries JSON validation issues. Negative
lengths still indicate UTF-8 diagnostics. The sparse evaluator and input
rules are shared with the JSON path.

The static preview only runs locally. To use `invoke` in a browser, route the
declared POST and optional GET paths to the native host on the same origin and forward the
`x-cohesive-revision` header both ways. The host checks a supplied revision
under its publication lease before evaluation and returns 412 on mismatch.
The revision identifies rules. Row versions are separate. The server always reads
its own current snapshot. Reconcile against the returned decision. Avoid
automatic retries after a transport or decoding failure because a write may
already have committed.

Use `cohesive build --browser ENTRY FILE` to require browser compatibility
before publishing. `cohesive types FILE` applies the same checks. Native
builds retain signed 64-bit support. State integers require a safe refinement
or unconditional literal bounds in the invariant. Command integers require
a safe refinement. Nested unbounded integers and arithmetic event outputs
without range evidence are rejected. Events may copy checked inputs and
state fields. Validation covers both applied and rejected decisions.

The default Cargo feature `host` enables the native binaries and HTTP
dependencies. The browser script selects a cdylib only for the Wasm build.
`cargo test --locked` exercises the mailbox on the native test target.
A Wasm trap retires that instance. Call `app.load` again to start fresh.
An HTTP error without a revision reports its status. Treat a failed response
after dispatch as an unknown outcome.
Rebuild the bundle on each new artifact revision. Browser code checks the
revision before preview, and domain rejections remain typed results. Numeric
inputs and outputs must be safe JavaScript integers. The original artifact
crosses the boundary as bytes so JavaScript never reconstructs the signed
integer literals or the bytes covered by the hash.

[wasm.rs](src/wasm.rs) exposes a synchronous, instance-owned byte buffer and
versioned calls for loading, validation, preview and snapshot management. The wrapper copies a request before each call and consumes
the result immediately. It refreshes views after potential memory growth.
Use a worker for large or frequent synchronous previews. No external Wasm
binding library, Lean installation or server is required in the browser.

Run `python3 rust/browser/test.py` after building both bundles. Set `CHROME`
if Chrome is outside the usual locations. The test uses an isolated headless
profile, compares the packaged interpreter with the Lean fixtures, exercises
the preview page and proxies real commands to the native host.

## What crosses the boundary

* [Lower.lean](../lean/Cohesive/Portable/Lower.lean) lowers typed paths, expressions
  and transition bodies. Only the entry's final compact JSON goes to stdout.
  A source location identifies the application declaration. Entity and operation
  names identify the contract. Ordered record schemas define field bindings.
* The artifact envelope across versions uses UTF-8 Lean `Json.compress` with sorted object keys, ordered arrays and
  no outer whitespace. SHA-256 covers the exact model bytes including the source
  location, seeds, HTTP policy, version and verification result. The CLI wraps
  those bytes as `{"sha256":"…","model":{…}}`. A change to any covered byte
  creates a new revision. No target plan is persisted. Trust the build producer.
  A digest detects corruption but anyone able to replace the artifact can
  recompute it. There is no signature or proof certificate.
* [Plan preparation](src/plan/mod.rs) prepares named reads and writes as typed slot indices.
  The scalar fragment supports flags, text, enums and signed 64-bit
  integers, literal text or enum outcomes, ordered guards, sets, emissions, branches,
  equality, integer comparison, conjunction and Boolean choice. Lean checks
  preservation over mathematical integers. IR v7 additionally checks each evaluated
  addition and subtraction for overflow.
  A command POST has one `/{id}` segment. A full decision on a declared entity
  also requires an earlier `/{partition}` segment.
  Collection creates use a separate literal path and both collection POSTs
  have empty bodies. IDs use ASCII
  letters, digits, underscores and hyphens. For other applications the JSON body supplies the command, including all fields without
  missing-value defaults. Extra fields are ignored. Outcomes map to HTTP status codes in Lean.
* [The native host](src/host/mod.rs) implements the `atomicEntity` requirement in memory.
  The first failed guard rejects without mutation. Every expression reads
  the original row. Only a safe final candidate replaces it under a per-key
  lock. Full decision responses include emissions. No delivery, durable receipt or
  retry guarantee is implied. A durable requirement fails preparation.
* [Receipt-backed commands](src/host/storage.rs) require an explicit
  operation occurrence. `MemoryCommands` supports direct commands for the
  lifetime of one store. `PostgresApplication` also supports durable receipts,
  [bounded iteration](RECOVERY.md#bounded-iteration), [scheduled retries](RECOVERY.md#scheduled-task-retries)
  and [bounded parallel task groups](RECOVERY.md#bounded-task-groups). A required [workflow lifetime](RECOVERY.md)
  also needs a qualified deployment with a dispatcher. See [storage and retries](examples/fulfillment/README.md#storage-and-retries).
  The compiler can build and inspect these artifacts independently of the
  development host, which refuses to serve them.
* [The CLI](src/bin/cohesive.rs) builds the SDK modules once, polls the entry file every
  75 ms and checks changed bytes again after 25 ms before launching Lean.
  An edit during compilation discards both stale plans and stale diagnostics.
  Save by atomic replacement to avoid exposing a partial file. Restart
  after changing SDK or shared example modules. Loading and verification run off the request
  executor. Requests pin the revision after buffering the body and before
  routing. Publication waits for admitted requests, requires identical entity,
  ordered state shape and seeds, and checks every retained row against the new
  invariant. This scan pauses admission. Invalid changes leave the previous
  revision intact. An explicit restart discards memory. There is no migration.

## Evidence and limits

The Lean kernel checks `safe_iff`, `admitted_limits` and the imported symbolic execution theorems.
The independent bounded check explores up to four commands from the seeds with
expected counts −1, 0 and 1. The release and dev paths both require valid seeds
and a Z3 unsatisfiable result for the one-step violation formula. Unknown or
failed checks stop publication. A satisfying model is replayed through Lean's
`Transition.decide`. Rust still checks the candidate invariant before commit.

Run `python3 Tests/Runtime.py` from `lean/` with the release binaries on PATH.
The suite compares Lean decisions to HTTP, tests malformed artifacts, checks
concurrent activation and exercises reload failures in a disposable directory.
[Generated codecs](src/plan/codec.rs) decode schemas, references, validation,
expression trees, logical queries and transition programs on both native
and Wasm targets. The [query tests](src/plan/codec_tests/query.rs) execute
re-encoded plans and compare them with Lean's ordered results.
The [application tests](src/plan/codec_tests/application.rs) check legacy
and framed publication, exact query pins and independent HTTP and JSON
Lines bindings on the same command.
The [process tests](src/plan/codec_tests/process.rs) check host-only workflow
and schedule contracts against Lean fixtures. The [journal tests](src/plan/codec_tests/journal.rs)
check the distinction between caller-supplied evidence and persisted outcomes.
[Admission](src/plan/mod.rs) still links and validates the model in Rust.
These conformance examples provide evidence for the tested subset without
establishing formal equivalence.

Historical measurements before the catalog migration used macOS arm64,
release binaries, a 1,072-byte sample,
Lean 4.36.0 and Z3 4.13.4. These measurements describe one development machine. The CLI logs phase timings for each revision.

| Measurement | Observed |
| --- | ---: |
| Freshly unpacked SDK to listening, toolchain already installed | 4.62 s |
| Dev process to observed ready with SDK modules cached | 0.81 s |
| Guard save to changed HTTP response in two runs | 0.68 s, 0.95 s |
| Standalone process to listening | 50 ms |
| Standalone artifact file read | 49 µs |
| Digest verification and JSON decode | 116 µs |
| Plan preparation | 6 µs |
| Standalone loopback HTTP p50 / p95 | 65 / 93 µs |

The HTTP sample used a single persistent Python client, 100 warmup requests
and 1,000 sequential already-active requests. It includes client and loopback
overhead. Dev compilation, solver execution and stdout transfer are timed
together. The standalone file read measures transfer separately for that path.
The observed edit time is dominated by Lean and verification. Measure persistent
elaboration before investing in a binary format or incremental plan replacement.

[Cosmos persistence](https://github.com/cohesivesystems/cohesive/issues/706)
and [relation and process execution](https://github.com/cohesivesystems/cohesive/issues/707)
remain follow-on work.
