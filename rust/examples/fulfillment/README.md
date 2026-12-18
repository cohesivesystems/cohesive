# Standalone order fulfillment for G0

The [Lean application](../../../lean/Examples/Benchmark.lean) runs on PostgreSQL
through a native Rust host. This is a development baseline for
[#725](https://github.com/cohesivesystems/cohesive/issues/725).
The service runs without Aspire, .NET, Lean or an evaluator at runtime.
This page describes the PostgreSQL-only profile. For inventory in Cosmos,
see [mixed storage and external requests](../REALIZATION.md).

The [reserve transition](../../../lean/Examples/Shared/StockEvents.lean)
records `StockReserved` and, on depletion, `StockDepleted` in the same
PostgreSQL receipt as the decision. The G0 HTTP contract is unchanged.
Inspect the stored decisions after a run with

```sql
SELECT jsonb_array_length(decision->'emissions') AS events,
       count(*) AS decisions, avg(pg_column_size(decision)) AS mean_bytes
FROM cohesive.receipts
WHERE operation = 'fulfillment/reserve'
GROUP BY 1 ORDER BY 1;
```

This measures the JSONB decision column alone. It excludes indexes, other
receipt fields, WAL and any future delivery mechanism. A later release
compensates the stock change and leaves the reservation receipt intact.

## Declaring entity HTTP routes

```lean
def entityApi : Api where
  name := "entities"
  endpoints := [
    .post "draft" "/orders" draft,
    .get "order" "/orders/{id}" orderSummary,
    .get "stock" "/inventory/{id}" stockSummary,
    .post "submit" "/orders/{id}/submit" (.action submit (.fixed ()) orderSummary)
      (respond { submitted => 200, notDraft => 409 }) ]
```

The [linker](../../../lean/Cohesive/Portable/Link.lean) checks exact
operation references, the status table and the projection's root. The
generated codec carries the `http-action` requirement. Rebuild the deployment
before using this host. Existing database pins still require an explicit
upgrade or a fresh database.

* Use `.fixed ()` for an empty command, or a typed record such as
  `.fixed row{ held := true }` for a bodyless action. The caller cannot
  override it. Both Lean and Rust check fixed arguments before serving.
* Use `.json` to bind the command schema including defaults and refinements.
  Duplicate members and malformed JSON fail with 400, unsupported media
  with 415, and structured input issues with 422. Model guards run later.
* Each outcome has an explicit status. Success returns a point projection
  of the committed row. A rejection returns only the wire code with `.code`
  or the status and code with `.problem`. Missing subjects return an empty 404.
* The [router](../../src/host/postgres/http.rs) uses a trusted deployment
  partition and one fresh occurrence per direct command POST. A stale revision fails with
  412 before execution. An uncertain write can have committed. Repeating a
  direct command creates a new occurrence. Use the durable workflow admission endpoint
  for retries that need a retained identity.
* Mount `pg.http_router().await?` after verifying the deployment. In a mixed Axum
  service this supplies the fallback. Explicit host routes win, so keep their
  paths disjoint. No JSON Lines alias is needed for HTTP dispatch.

The design follows [Cohesive.Api](../../../src/Cohesive.Api/README.md),
[execution bindings](../../../src/Cohesive.Api.Execution/README.md) and the
[ASP.NET transition adapter](../../../src/adapters/Cohesive.Adapters.AspNet/Entities/TransitionEntityApiOperationBinding.cs).
The API owns presentation, the runtime owns the commit, and rejection never
discloses a candidate. This first profile supports one entity key and a
whole command or constant record. Composite request mapping, authorization,
OpenAPI and receipt-backed entity clients remain separate work. The memory
receipt adapter rejects HTTP bindings.

## Order details and availability

[Benchmark.viewApi](../../../lean/Examples/Benchmark.lean) binds two GETs
to the same typed `details` catalog query. The HTTP adapter passes the
decoded key directly to the query. No JSON Lines alias is needed.

The [Lean declarations](../../../lean/README.md#project-a-catalog-query-over-http)
reuse one reservation projection with different identity labels. Each view
captures its query. Both endpoints inherit [response limits](../../../lean/README.md#api-defaults-and-overrides)
from the orders API. Lean resolves per-field overrides before export.
Named and inline GETs lower to the same ordered selectors and response limits. No
projection function crosses the wire. The [client test](workflow_http.py)
changes the routes and projections in Lean and exercises the generated
TypeScript against the same Rust host.

The [view syntax](../../../lean/README.md#how-paths-work) checks each
receiver against its scope. The fulfillment projection selects
`line.stock!.available`. A different view may choose `line.stock?.available`
and receive a nullable number. A selection such as
`order.reservations[*].stock?.available` preserves missing entries as null.
The first projection uses the query's collected items, so it issues no
additional stock reads.

| GET | Existing order | Existing order with no reservations |
|---|---|---|
| `/orders/{id}/details` | Order ID, status and reservations with `id` | Order with `reservations: []` |
| `/orders/{id}/availability` | Reservation array with `reservationId` | `[]` |

A missing order gives an empty 404 for either route. Items include SKU,
quantity and current available stock. The C# [reference endpoints](https://github.com/cohesivesystems/cohesive-evals/blob/2859341b0836965113c317177d35351e05facae5/cross-layer/order-fulfillment/conditions/cohesive/src/Fulfillment.Application/Program.cs)
also build both replies from one details read. Querying availability
directly would lose the distinction between absence and an empty order.

* The [planner](../../src/plan/view.rs) resolves the text key, collection,
  sort field and scalar slots before serving. A duplicate root, absent
  required join partner or projected integer outside the signed 32-bit range
  fails the read with 500 `ExecutionFailed`. No partial list is returned.
* The C# [nested assembler tests](../../../src/Cohesive.Adapters.Aspire.Tests/NestedResultTests.cs)
  cover grouping repeated join rows by identity and conflicting duplicates.
  Here `collect` already supplies one bag per parent. Views retain duplicates
  and sort stably by UTF-16 ordinal reservation ID in Rust. Any identity
  grouping belongs in the relation.
* The [reference response limits](https://github.com/cohesivesystems/cohesive-evals/blob/2859341b0836965113c317177d35351e05facae5/cross-layer/order-fulfillment/conditions/cohesive/src/Fulfillment.Application/ReadResults.cs)
  apply independently to each final response. More than 1,000 items or
  1,000,000 bytes of [compact web JSON](../../src/host/postgres/http/encoding.rs)
  gives 422 `ReadResultTooLarge`. The row limit counts
  all emitted collection elements, including any additional `[*]` maps.
  These are materialized response limits.
  They do not bound database work or peak memory.

Generate a pinned client after building the deployment with the database feature.

```sh
mkdir -p rust/target/views
rust/target/release/cohesive view-types rust/target/benchmark.cohesive > rust/target/views/views.ts
cp rust/browser/runtime.ts rust/target/views/
```

```ts
import { views } from "./views.js"

const order = await views.details(origin, orderId)
const lines = await views.availability(origin, orderId)
```

An empty 404 resolves to `undefined`. A failed projection throws
`ViewHttpError` with its status and code. Each call observes a fresh
snapshot, so a concurrent update may change the result between requests.

## Cancel an unshipped remainder

The [separate deployment](../../../lean/Examples/Remainder.lean) exercises
[synchronous HTTP transactions](../../../lean/design/Transactions.md#synchronous-http-transactions)
on a partial-release fixture. It binds `POST /orders/{id}/cancel-remainder`
and `GET /orders/{id}/reservation-balance` to one balance query. The command
credits only unshipped units. Reservation keys are independent of order IDs.
Both routes run in the generic host. This fixture seeds its own database
and does not migrate the benchmark checkpoint.

Run from the repository root with PostgreSQL 17 Alpine available in Docker.

```sh
(cd lean && lake build)
cargo build --manifest-path rust/Cargo.toml --features databases --locked --bins
docker pull postgres:17-alpine
python3 -B rust/examples/fulfillment/remainder.py --bin rust/target/debug
```

The test injects a failed result projection and a deferred PostgreSQL
constraint error. Both must leave the original order, stock, reservation
and receipts intact. It also races shipping against cancellation, races
duplicate cancellations and repeats the command after killing the host.

## Workflow admission and polling

[Benchmark.workflowApi](../../../lean/Examples/Benchmark.lean) binds
one exact workflow to a POST, a GET and a result projection. The host owns
the partition. The input profile accepts a flat JSON object with exactly
the workflow fields plus a distinct nonblank text identity. Text must be
nonblank without NUL. Integers must fit signed 32 bits. Flags are booleans.
Malformed, duplicate, missing, extra or invalid fields return 400 before
admission. Zero and negative quantities reach the domain. A non-JSON
media type returns 415. A stale revision returns 412.

| Request | Result |
|---|---|
| `POST /fulfillment` with `{"requestId":"R","orderId":"A","sku":"X","quantity":1}` | 202 with `operationId` and `resultUrl`. Repeat the same binding, identity and input to get the same receipt. |
| Same identity with another binding or input | 409 `RequestIdentityConflict`, even at capacity |
| New identity at capacity | Empty 503. Existing admissions remain visible. |
| GET the returned URL | Empty 202 while pending, 200 with `status` and `outcome` for a public result, or 500 `ExecutionFailed` |
| GET an unknown ID or use another binding's poll route | Empty 404. Polling cannot admit or resume work. |

The [dispatcher](../../src/host/postgres/admission.rs) shares one worker
across router mounts on the same application. Read results are never cached.
A deployment selects local retention or [automatic recovery](../../RECOVERY.md).
Storage errors are distinct from retained execution failures. On an uncertain
admission retry the original input under its original key within the retention
lifetime. Keep one active dispatcher per deployment.

This follows the C# [start contracts](../../../src/Cohesive/Execution/ProcessStartContracts.cs)
and [durable admission](../../../src/adapters/Cohesive.Adapters.DurableTask/DurableTaskProcessStartAdmission.cs)
in resolving replays and conflicts before consuming quota. The G0 profile
uses one caller identity key per deployment and the existing empty 503 for
capacity. C# also distinguishes command, idempotency and instance conflicts,
checks authority grants and supports quota policy changes. This host assumes
a trusted local scope. Binding isolation alone does not authorize a caller.

Generate the paired TypeScript methods from a verified deployment using
the CLI built with `databases`. From the repository root after packaging, run

```sh
mkdir -p rust/target/workflows
rust/target/release/cohesive workflow-types rust/target/benchmark.cohesive > rust/target/workflows/workflows.ts
cp rust/browser/runtime.ts rust/target/workflows/
```

```ts
import { workflows } from "./workflows.js"

const receipt = await workflows.fulfill(origin, {
  requestId: "R", orderId: "A", sku: "X", quantity: 1
})
const result = await workflows.poll(origin, receipt.operationId)
// null means pending, undefined means unknown, otherwise inspect result.outcome
```

The generated client pins the program revision and only projects the
admission pairs. Poll once per call. The caller owns the polling interval
and retry policy. Transport errors throw. `WorkflowHttpError` exposes the HTTP
status and any workflow error code. With Node and the repository TypeScript
compiler installed, run `python3 -B rust/examples/fulfillment/workflow_http.py`
to rebind workflows and views in Lean, compile both clients, check recovery
and compare optional and required reads after removing a stock row.

## Reproduce the development check

From the repository root, use the checked-in Lean toolchain, Z3 on PATH,
Rust with Cargo, Python 3.10+ and Docker. The runner creates a fresh container
for each suite and publishes PostgreSQL only on loopback.

```sh
(cd lean && lake build Examples.Proofs.Benchmark)
bash rust/package.sh
docker pull postgres:17-alpine
python3 -B rust/examples/fulfillment/check.py --storage --evals ../cohesive-evals
```

The `--storage` flag runs the Rust conformance tests against disposable
databases, including a restart after a lost reply and a workflow replay after
the HTTP process exits. Omit `--evals` for the independent CI smoke test. It includes an intentional
receipt constraint failure (SQLSTATE 23514). The failed insert must leave
no reservation. The earlier stock decrement and order submission must survive.
It also checks compensation, replay, setup gating and the stored model pin.
Run `cargo test --manifest-path rust/Cargo.toml --features databases --locked --lib`
for the projection, encoding and dispatcher tests.

With a local evaluator checkout, [check.py](check.py) reads only the shared
[public suite](https://github.com/cohesivesystems/cohesive-evals/blob/2859341b0836965113c317177d35351e05facae5/cross-layer/order-fulfillment/conditions/conventional/tests/contract_tests.py)
and its HTTP client and error module from commit
`2859341b0836965113c317177d35351e05facae5`. It runs the suite unchanged against
its own seed on a separate database. The baseline produces 52 observations.
The evaluator working tree is unused. No grader or task is packaged.

## Declare and build the deployment

[BenchmarkDeployment.lean](../../../lean/Examples/BenchmarkDeployment.lean)
binds the [application](../../../lean/Examples/Benchmark.lean) to a versioned
PostgreSQL resource, an entity publication protocol, a process executor and
an admission queue. Evaluate `deployment.diagnostics` in Lean to see all
static policy gaps together. Export also checks application linking and
transition obligations. The Rust driver checks the entire nested application,
including whether every workflow can run on the serial executor.

From `lean/` with the packaged SDK on PATH, build the two projections independently.

```sh
cohesive build Examples/BenchmarkApplication.lean application.cohesive
cohesive deployment Examples/BenchmarkDeployment.lean benchmark.cohesive
```

The generic database host requires a `postgres-serial/11` deployment. Rebuild
bundles with `bash rust/package.sh` to include the write mode in each mapping.
This profile carries [ordered partition components](../../../lean/design/Storage.md#executable-partitions).
The durable example stores inventory by SKU and reservations by a tuple of
literal tag, scope and ID while keeping the same PostgreSQL journal.
The storage pin includes the coordinator, secondary resources and placements
alongside the application and partition. Only the journal pins admission
capacity. Bump the infrastructure revision when changing the declaration. Deploy reviewed artifacts through a trusted channel.
Checksums detect changes but cannot authenticate approvals.

The local profile requires PostgreSQL 17 with a read committed session
default and synchronous acknowledgment. Setup checks settings before DDL.
Inspection reports the declaration and its digest under `deployment`, the
observed session under `settings`, and mismatches under `drift`. The database
URL stays outside the declaration. The adapter assumes homogeneous sessions
across its pool. It does not provision PostgreSQL or change cluster defaults.

`admission.acceptLoss?` records who accepts losing pending requests, polling
handles and duplicate suppression on restart, and why. It applies only to the
local queue in this composition. Its lifetime capacity must be between 1 and
100,000. A missing owner or rationale blocks deployment. Queue acceptance
cannot waive a storage requirement, request exclusive turns or supply a
recovery scheduler. The [Lean proof](../../../lean/Examples/Proofs/Benchmark.lean)
covers the durability diagnostic. Live checks and adapter tests cover separate
premises. Approval authentication, expiry and revocation remain external.

## Recover after a host crash

The default benchmark permits queue loss. The durable application separately
requires `durability := .required` on `fulfillment/submit@3`. Inspection
lists the exact targets under `deployment.durableWorkflows` and the chosen
executor under `deployment.infrastructure.processes`. To retain
HTTP identities and continue admitted work automatically, provision a fresh
database and use `rust/target/durablefulfillment.cohesive` from the package
build in place of `benchmark.cohesive`. The [recovery guide](../../RECOVERY.md)
covers the Lean deployment, PostgreSQL permissions, crash tests and limitations.

## Serialize commands on selected keys

The default `concurrency := .optimistic` lets commands evaluate concurrently and fences
publication with a version check. In [Serialized.lean](../../../lean/Examples/Serialized.lean),
inventory and reservations also require successive commands for the same
key to observe state under a live transaction lock. Orders keep the default.

```lean
def orderedService : Application := { service with
  revision := 4
  entities := [
    orders,
    { inventory with concurrency := .serialized },
    { reservations with concurrency := .serialized }] }

def orderedDeployment := realize orderedService { localInfra with
  id := "fulfillment/serialized"
  entities := .keyedTransactions }
```

Build with `bash rust/package.sh`. To exercise this profile, use
`rust/target/serialized.cohesive` in place of `benchmark.cohesive` in the
commands below, with a fresh database for the changed application pin.
The standalone archive retains the default. With `--evals`, the runner
checks both deployments against the same public suite in separate databases.

Look for two `serialized-commands` witnesses under `deployment.witnesses`
and the `transactionLocks` permission check under `decisions` in
`inspect-infra`. An optimistic deployment produces
`serializedCommandsUnavailable`. The [Lean theorem](../../../lean/Cohesive/Assurance.lean)
requires evidence on the named resource. A Cosmos conditional write cannot
discharge this obligation.

The [adapter](../../src/host/postgres/concurrency.rs) takes a transaction-scoped
advisory lock before reading the receipt or state, including for an absent
key. At Read Committed, a separate read after waiting sees the preceding
commit. For example, if a holder changes five units to three, the next
one-unit reservation leaves two. The same transaction keeps the version
fence and publishes the decision and receipt. Rejections, replay and rollback
release the lock too. Direct commands and each workflow step use this protocol.
Queries and the whole workflow acquire no such lock.

The [C# receipt adapter](../../../src/adapters/Cohesive.Adapters.Postgres/PostgresTransitionReceipts.cs)
locks during publication. This stronger guarantee starts before observation
and requires every writer to use the same protocol on one authoritative
database. The lock key uses 64 bits of SHA-256 over a versioned prefix
and length-prefixed partition, root and local key. Collisions add contention.
Each waiter occupies a pool connection and the 15-second statement timeout
applies. Retry an uncertain commit with the same occurrence and intent.
There is no FIFO guarantee. Losing the session prevents a detached calculation
from committing through it. The calculation itself can still run, so
`.exclusiveTurns` across failover remains unsupported.

## Declare the import

[LocalInfra.lean](../../../lean/Examples/Shared/LocalInfra.lean) describes the input separately from storage placement.

Use `dataImport` to name the document arrays and initialize the roots of
a fresh store. A plain `seed` copies every non-scope field. The reservations
fixture omits the compensation marker, so its projection sets it explicitly.

```lean
open Cohesive Cohesive.Storage
open scoped Cohesive.RelationSyntax

abbrev ReservationInput := shape {
  id : text, orderId : text, sku : text, quantity : integer }

def fulfillmentImport := dataImport {
  sources {
    orders : collection (importShape Order)
    inventory : collection (importShape InventoryItem)
    reservations : collection ReservationInput
  }

  seed Order from orders
  seed InventoryItem from inventory
  seed Reservation from reservations as line {
    id := line.id
    orderId := line.orderId
    sku := line.sku
    quantity := line.quantity
    released := false
  }
}
```

Set `imports := fulfillmentImport` in the infrastructure declaration.
The [alternate HTTP test](workflow_http.py) uses a different document.
Both seeds read the same raw product records. Inventory uses the nested
counts and a reservation resolves an external product reference to a SKU.

```lean
abbrev Balance := shape { onHand : integer, held : integer }
abbrev Product := shape { code : text, externalId : text, stock : object Balance }
abbrev ImportedLine := shape { id : text, orderId : text, product : text, quantity : integer }

def jobImport := dataImport {
  sources {
    sales : collection (importShape Order)
    products : collection Product
    lines : collection ImportedLine
  }

  seed Order from sales

  seed InventoryItem from products as p {
    sku := p.code
    available := p.stock.onHand - p.stock.held
  }

  seed Reservation from lines as line {
    id := line.id
    orderId := line.orderId
    sku := lookup p in products
      where line.product == p.externalId
      expect exactlyOne
      select p.code
    quantity := line.quantity
    released := false
  }
}
```

For a product with five units on hand and two held, inventory starts at
three. A missing product or a second matching product rejects the document.
A catalog can also declare lookup-only arrays. For a field with an explicit
default, the [Lean fixture](../../../lean/Tests/ImportCodecs.lean) uses

```lean
quantity := lookup r in rates where r.code == item.code
  expect atMostOne select item.units + r.extra otherwise item.units
```

The fallback runs only on zero matches. Even identical duplicate matches
fail. See [relational imports](../../../lean/design/Storage.md#relational-imports)
for layout rules and lookup costs.

Use `[]` for an empty collection. Omit the entire declaration to disable
file import. All source fields are required, even if a projection ignores
them. Extra input members fail validation. The identity must read a source
field directly, including a nested path. The partition always comes
from the application. A projection supplies each remaining field exactly
once in entity order. Scalar expressions support enum cases, checked integer
addition and subtraction, comparisons and short-circuit Boolean expressions.
Each evaluated intermediate must fit a signed 64-bit integer.

[Lean](../../../lean/Cohesive/Storage.lean) checks the target contracts, keys
and coverage and emits a complete mapping in root and field order.
[Rust](../../src/plan/import.rs) checks the mapping at admission and validates
each whole-row write against the admitted schema, refinements and invariant.
Duplicate members, unexpected columns and duplicate whole-row identities fail before storage
writes. Seeds must resolve references inside the document. Forward
references work.

This follows the C# [seed service](../../../src/Cohesive.Storage/Seeding/GenericRepositorySeedDataService.cs)
and [repository writer](../../../src/Cohesive.Storage/Seeding/RepositorySeedWriter.cs)
for named targets and validation before writes. Imports read the whole
document into memory. During seed, PostgreSQL creates its tables in a
transaction. Cosmos writes can
survive a later failure, including a failed PostgreSQL commit. Discard **all**
partial stores before retrying. There is no distributed commit.

The deployment digest covers the mapping. The storage pin tracks the running
model and placement. Changing a mapping alone never writes to a running store.
Use the exact connection names from the deployment in `COHESIVE_RESOURCE_<name>`.
Like the [Aspire First host](../../../eng/examples/aspire-first/PostgresCosmosWorker/Program.cs),
the runner supplies connection values separately. The coordinator takes a
PostgreSQL URL. Each Cosmos resource takes the port of its loopback gateway.
The [mixed example](../REALIZATION.md#two-storage-authorities) uses both.

## Write to an installed store

[Import.lean](../../../lean/Examples/Import.lean) targets the same application
and PostgreSQL installation as the benchmark. It accepts a partial set of
roots. Run this against an installed store containing order `O`.

```lean
def delivery := dataImport {
  sources {
    stock : collection (importShape InventoryItem)
    lines : collection ReservationInput
  }

  upsert InventoryItem from stock
  insert Reservation from lines as line {
    id := line.id
    orderId := line.orderId
    sku := line.sku
    quantity := line.quantity
    released := false
  }
}
```

From the packaged SDK directory with the same `COHESIVE_RESOURCE_primary`
as the original deployment, run

```sh
cohesive deployment Examples/Import.lean delivery.cohesive
echo '{"stock":[{"sku":"A","available":7}],"lines":[{"id":"R","orderId":"O","sku":"A","quantity":1}]}' > delivery.json
COHESIVE_SETUP=1 cohesive-runtime import delivery.cohesive delivery.json
```

This sets stock A to seven and inserts R. If R already exists or O is
missing, neither row changes. Use an empty `lines` array for counts alone.
The command never provisions tables. The seed command rejects these
mappings. Both commands require the explicit setup gate.

An upsert replaces a whole row without a caller version check. A repeat
with identical state leaves the version unchanged. A later retry can
overwrite intervening work, so reconcile after an uncertain commit.
This operation blocks other entity writes during publication. It bypasses
transitions and emits no events or receipts. See the
[write policies](../../../lean/design/Storage.md#write-policies) and
[import regression suite](imports.py) for concurrency and rollback details.

The default scope is the entire document. Use [transaction scopes](../../../lean/design/Transactions.md)
to opt into row, batch or partition commits and choose an isolation level.
Earlier units remain committed if a later unit fails.

## Commit a subset of workflow steps

[Scoped fulfillment](../../../lean/Examples/Scoped.lean) commits stock first,
then creates the line and submits the order together. On a domain decline,
the handler releases stock after the second transaction rolls back. See
[interruption rules](../../../lean/design/Transactions.md#claims-and-interrupted-execution)
before resubmitting.

[Durable saga](../../../lean/Examples/Shared/Saga.lean) commits the reservation and
line separately. A declined submission releases the line before returning
stock. A refused line release stops compensation and preserves the stock
reservation for intervention. The [journal](../../RECOVERY.md#atomic-blocks-and-sagas)
resumes at the first unpublished block. For the
[mixed deployment](../../../lean/Examples/MixedSaga.lean), the journal can
[recover a stock correction](../../RECOVERY.md#independent-saga-participants)
whose reply was lost after Cosmos committed it.

From the repository root, run
`python3 rust/examples/fulfillment/scopes.py --bin rust/target/debug` with
Docker available and the database binaries built.

## Invoke a transition for each row

[Invoke.lean](../../../lean/Examples/Invoke.lean) reuses the fulfillment
command. The source line supplies a SKU, an occurrence ID and the quantity.

```lean
def stockRequests := dataImport {
  sources { lines : collection ReservationInput }
  invoke takeStock from lines as line on line.sku occurrence line.id {
    quantity := line.quantity
  }
}
```

With the benchmark application already installed and stock for SKU A,
run from the Lean directory with the same primary database setting.

```sh
cohesive deployment Examples/Invoke.lean requests.cohesive
echo '{"lines":[{"id":"request-1","orderId":"O","sku":"A","quantity":1}]}' > requests.json
COHESIVE_SETUP=1 cohesive-runtime import requests.cohesive requests.json
```

This reserves stock only. The source schema requires `orderId`, but the
stock command does not use it or create a reservation row. Use a fresh ID
for each intended change. Repeating a committed request returns its stored
decision internally without deducting stock again. A changed quantity
under that ID or a refusal for insufficient stock aborts the document.
See [transition imports](../../../lean/design/Storage.md#transition-imports)
for execution order, receipt retention and transaction limits.

## Run the service

Extract `rust/target/cohesive-fulfillment.tar.gz` on the build platform.
Set `COHESIVE_RESOURCE_primary` to a dedicated empty UTF-8 PostgreSQL 17 database.
The setup user needs permission to create the `cohesive` schema. The serving
role needs schema usage, table reads, entity inserts and updates, receipt
inserts, invocation inserts and outcome updates, and sequence access. The SQLx profile requires verified
TLS except for explicit `sslmode=disable` with a loopback IP.

```sh
echo '{"orders":[],"inventory":[{"sku":"widget","available":5}],"reservations":[]}' > seed.json
COHESIVE_SETUP=1 ./cohesive-runtime seed benchmark.cohesive seed.json
./cohesive-runtime inspect-infra benchmark.cohesive
COHESIVE_ADDR=127.0.0.1:8080 ./cohesive-runtime serve benchmark.cohesive
```

Setup validates rows and reservation references before publication. Repeating
setup fails. The host verifies the artifact digest, partition and schema
format, the required primary keys, and logged tables and synchronization for
the durable profile. Use a fresh database for format 3 and the `postgres-receipts/2`
qualification profile. There is no automatic migration of rows or receipts.
The [alternate HTTP test](workflow_http.py) seeds with renamed inputs and
a renamed coordinator after removing all JSON Lines endpoints. See the
[scope and storage design](../../../lean/design/WorkflowHttp.md#application-scope-and-storage-realization).

There is no HTTP setup path. This local host supplies one fixed partition and
has no authentication layer.

```sh
base=http://127.0.0.1:8080
curl -sS -X POST "$base/orders"
# Copy the returned id into ORDER_ID.
curl -sS -H 'Content-Type: application/json' -d \
  "{\"requestId\":\"demo\",\"orderId\":\"$ORDER_ID\",\"sku\":\"widget\",\"quantity\":2}" \
  "$base/fulfillment"
# Poll the returned resultUrl on the same host until completion.
curl -sS "$base/orders/$ORDER_ID/details"
```

## What runs where

* Lean owns the order, stock and reservation schemas, guards, outcomes,
  existing-reservation checks, compensation and correlated details query.
  The [ordinary Lean proofs](../../../lean/Examples/Proofs/Benchmark.lean)
  establish invariant preservation for both adjustments and exact restoration
  on immediate compensation with the same quantity and no intervening write.
  They concern the decisions, independent of delivery and database behavior.
* The [PostgreSQL adapter](../../src/host/postgres.rs) interprets the same
  [prepared command protocol](../../src/host/storage.rs) as the in-memory
  reference. The serial process interpreter identifies each step by its
  compiled task slot within a durable invocation. It excludes loops, forks,
  waits and child calls because those require richer occurrence identities.
* Key lookups run in PostgreSQL. [Catalog acquisition](../../src/host/postgres/catalog.rs)
  reads an ordered statement snapshot on the caller's transaction when present.
  The host can push mandatory text equalities into that statement. The
  [bound query](../../src/plan/query/lookup.rs) must prove a direct filter
  for every source. For example, if an order ID equals the request argument
  and the child receives that same ID, both scans can use the argument.
  A different correlation field, a repeated source, a join or a remote
  participant keeps the full snapshot path for that query.
* PostgreSQL matches an identity by root, route and key. Other fields use
  escaped JSONB property names and exact text comparison under C collation.
  [Declared equality indexes](../../../lean/design/Storage.md#secondary-equality-indexes)
  are provisioned and verified separately. An unindexed predicate may scan the table. All branches share one snapshot even under read committed.
  Rust checks the acquired routes, keys, shapes and invariants and reruns
  the original operators, including filters, grouping and scalar cardinality.
  Rows excluded by acquisition are outside these checks. A selective read
  cannot detect corruption elsewhere in the store.
* Acquisition rejects more than 20,000 candidate rows across sources after
  pushdown, probing one extra row without publishing a prefix. Full snapshots
  retain the same limit over the complete sources. The interpreter work
  limit applies to the acquired bags. Public view limits of 1,000 reservations
  and 1,000,000 encoded bytes remain separate.
* The [Lean application](../../../lean/Examples/Benchmark.lean) owns entity routes,
  workflow admission and polling, and both view projections.
  [The generic CLI](../../src/bin/shared/database.rs) mounts the shared router. There is no public JSON Lines listener.
* In the default deployment [the dispatcher](../../src/host/postgres/admission.rs) uses the declared capacity of 1,000 admitted request identities and
  results for this host lifetime. A single worker survives caller disconnects.
  Duplicate input returns the same operation even after failure or at capacity.
  A conflicting reuse returns 409. Physical failures surface as execution
  failures and can leave earlier steps committed. No automatic retry, crash
  recovery or isolation across independent intents is promised.

## Inspect the storage binding

`inspect-infra` opens the same database as the serving host. It issues only
inspection queries, starts no workers and exits before binding a port. It prints
a JSON report with the expected model digest, partition, profile revision and
one decision per storage requirement. The [storage witnesses](../REALIZATION.md#inspect-the-storage-proof)
map each entity and requirement to a named resource and construction. A missing check produces a nonzero exit
status. Connection and query failures can prevent a report and also fail closed.

The [Lean rules](../../../lean/Cohesive/Infra.lean) connect semantic demands
from the linked catalog to PostgreSQL. Each decision lists the required
observations in `rule.checks`, the protocol in `rule.adapter`, and external
conditions in `rule.assumptions`. The `missing` array lists every check that
failed. An empty array qualifies that rule under its stated assumptions.

| Requirement | Example gap | Operator response |
| --- | --- | --- |
| `create-if-absent` and both receipt profiles | `entityKey` | Restore the immediate primary key on `(root, route, key)` after reconciling duplicates. |
| Both receipt profiles | `deploymentPin` or `writable` | Select the matching initialized database and a read-write session. |
| `durable-receipts` | `loggedReceipts`, `fsync` or `synchronousCommit` | Check for lost decisions before restoring logged storage and synchronous local commits. |

A failed durability check blocks this benchmark. Switching the application to
`atomicReceipts` changes the semantic contract and the model digest. An operator
cannot waive a failed check by editing a saved report. Normal startup always
[checks again](../../src/host/postgres/qualification.rs) on one transaction
snapshot. The checks do not run on every order. They cover neither subsequent
drift nor every table permission, trigger, writer or provider failure mode.

Under the default local admission and optimistic policy, concurrent attempts can evaluate
the same subject. A version check controls publication. Exclusive turns,
durable HTTP admission, automatic workflow recovery, external delivery and
replica failover each need their own evidence.

## Storage and retries

`PostgresApplication::prepare(bytes, url)` resolves the private reservation
initializer from the Lean artifact. The deployment pin covers exact operation
and entity revisions, the trusted partition and the creation condition.
Initialize a fresh store or call `verify()` before serving. This profile assumes
exclusive management of the schema, a single authoritative database, reliable
storage and no writers bypassing the version protocol. Startup checks cannot
establish provider failure behavior or detect subsequent configuration drift.

Use `command_once(occurrence, method, key, input)` with a stable occurrence
when the embedding service needs replay. `command` allocates a new occurrence
on each call. The receipt lookup compares the operation, root, local key and
normalized command within the pinned deployment. Replaying a matching
occurrence returns the original decision even after other writes. Reuse with
different intent fails. A different occurrence targeting an occupied
creation key fails even when the inputs match.

For an update the adapter compares the observed version. For creation it
uses an insert protected by the primary key. A rejected decision leaves
state unchanged. A failed receipt insert rolls back any tentative mutation.
After a conditional conflict the runtime looks for a matching winning receipt.
Unexpected database errors propagate without a blind retry. A lost reply can
be resolved with the same occurrence. Retain receipts and invocation records
for the entire retry horizon. This prototype has no automatic pruning.

This follows the C# [operation identity](../../../src/Cohesive.Storage/EntityTransitionOperationRepository.cs)
and [conditional conflict protocol](../../../src/Cohesive.Storage/EntityTransitionCommitProtocol.cs).
The Rust profile stores normalized values in a dedicated deployment and
checks for a receipt before execution. C# also supports additional authority
scopes and creation-intent lookup across occurrences. This profile leaves
cross-occurrence business matching to Lean. It offers no replacement mode,
outbox delivery or cross-partition commit.

In the default deployment a public polling ID is local to the HTTP process. The worker allocates a
separate database invocation ID before executing the workflow. Reusing a
completed invocation with identical input returns its stored outcome.
An incomplete invocation fails closed, including after a crash between the
last step and completion. Earlier steps remain committed. The example has
no scheduler to resume it and no durable mapping from HTTP request IDs to
invocation IDs. Do not infer cross-restart HTTP deduplication from step replay.

## Qualification still open

The public run exercises HTTP behavior. It does not register a scored condition.
The generic host gets its fixture mappings from the Lean deployment.
Follow-up work includes generated entity bindings, a pinned SDK and image digest,
an isolated editable application outside the SDK source tree and qualification
with the evaluation maintainers. Keep benchmark materials outside that workspace.
