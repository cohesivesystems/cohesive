# Lean examples

[StockReview](StockReview.lean) resumes an existing workflow from a participant message. [Compare notice and typed signal delivery](../design/Protocols.md#resume-a-registered-workflow).

[TenderRounds](TenderRounds.lean) negotiates up to two revisions in one durable workflow. [See the turn and replay rules](../design/Protocols.md#negotiate-across-multiple-turns).

[TenderCarrier](TenderCarrier.lean) packages the [carrier model](Shared/Carrier.lean), which binds an incoming protocol message to a private entity transition and a durable workflow that sends a counteroffer or decline. [Run the example](../../rust/RECOVERY.md#commit-an-offer-and-schedule-review).

Put the SDK binaries and Z3 on PATH and run one example from the Lean
project directory. [Fleet](Fleet.lean) is the smallest externally keyed
`Application`. [Fulfillment](Fulfillment.lean) shows a declared entity with
references. [Store](Store.lean) composes multiple modules and workflows.
[Benchmark](Benchmark.lean) adds dynamic quantities, compensation and live
reservation views for the [standalone G0 service](../../rust/examples/fulfillment/).
[Its proofs](Proofs/Benchmark.lean) use ordinary Lean theorems over those decisions.
[Interactions](Interactions.lean) inspects its [logical graph](../design/Interactions.md).
Run `lake env lean --run Examples/Interactions.lean fulfill` to see the workflow's
calls and reads, or omit `fulfill` for the full graph.
[Flows](Flows.lean) links two private warehouse subscribers and checks which
channel configuration can serve both. Run `lake build Examples.Flows` and
`lake env lean Tests/Flows.lean` to inspect the typed flows and rejection reasons.
[OrderSplit](OrderSplit.lean) reuses the same customer and order projections
for an offline migration and a [durable subscription](../design/Subscriptions.md).
Run `cohesive subscription Examples/OrderSplit.lean orders.cohesive` with the
database-enabled SDK to compile the graph and its placement. Append
`--placement local` for a separate consumer with a SQLite warehouse.
[Multiplex](Multiplex.lean) compares a shared ordered connection with separate sessions.
Run `lake build Examples.Proofs.ReliableChannel Examples.Proofs.Multiplex` and
`lake env lean Tests/Multiplex.lean` to inspect loss, retransmission and channel
[assessment](../design/Interactions.md#composing-a-reliable-channel-over-datagrams).
[Protocols](Protocols.lean) builds an inbox delivery channel over the ordered
carrier. Run `lake build` and `lake env lean Tests/Protocols.lean` to inspect
[the stack](../design/Interactions.md#protocol-composition), a lost receipt,
restart and the remaining settlement obligation.
[Tender](Tender.lean) composes negotiation with human rate approval.
Run `lake env lean Tests/Tender.lean` to inspect [the three roles, six directions
and separate journal assumption](../design/Protocols.md).
[TenderService](TenderService.lean) deploys the same agreement to a
[shared journal on SQLite or PostgreSQL](../../rust/RECOVERY.md#run-a-durable-conversation).
Its `participants` profile runs [three independently hosted mailboxes](../../rust/RECOVERY.md#run-a-participant-over-http).
[Receivers](Receivers.lean) maps published stock facts to a keyed transition
and a workflow start. Run `lake env lean --run Examples/Receivers.lean --inspect` to
inspect source and sink ports, worker policy, required facilities and channel evidence.
[Composition checks](Proofs/Composition.lean) reuse the same named transformation
over a snapshot and a stream, then bind it to a private workflow.
[Settlement proofs](Proofs/Settlement.lean) separate retry safety from progress. Use `cohesive deployment Examples/Receivers.lean receivers.cohesive`
to build the [durable PostgreSQL example](../../rust/RECOVERY.md#relational-flows). [Receiver checks](Proofs/Receivers.lean) exercise dispatch.
[Temporal checks](Proofs/Temporal.lean) compare snapshot queries, late facts
and replay after a correction. [Change flows](Proofs/TemporalChanges.lean)
use the same language for warehouse reassignments.
[BenchmarkApplication](BenchmarkApplication.lean) exports the application alone.
[BenchmarkDeployment](BenchmarkDeployment.lean) composes it with PostgreSQL,
serial replay and a bounded local queue. Run `cohesive deployment Examples/BenchmarkDeployment.lean benchmark.cohesive`
to build the standalone host's input. [LocalInfra](Shared/LocalInfra.lean) declares
[fixture imports](../../rust/examples/fulfillment/README.md#declare-the-import) for the shared Rust runtime.
[DurableFulfillment](DurableFulfillment.lean) retains the same application and
selects [automatic recovery on PostgreSQL](../../rust/RECOVERY.md).
[Serialized](Serialized.lean) requests per-key command serialization for inventory
and reservations. Build it with `cohesive deployment Examples/Serialized.lean serialized.cohesive`.
[Mixed](Mixed.lean) places inventory and its receipts in the Cosmos emulator.
[Its storage proof](Proofs/Realization.lean) states the observations and provider
assumptions under which the selected resources discharge all five obligations.
[FreightHttp](FreightHttp.lean) connects a typed request to a local routing service.
See [running both examples](../../rust/examples/REALIZATION.md) for prerequisites,
verification commands and the limits of the local adapters.

[Ranked picking](Picking.lean) combines an order ledger with three external
read tables. Follow [the registration and ordering example](../design/Storage.md#read-a-ranked-page-from-live-tables)
and run `lake build Examples.Proofs.Picking` from `lean/` to check grouped
demand, stock loss and an unknown location locally.

[History](History.lean) adds a [controlled PostgreSQL import](../design/Storage.md#import-an-immutable-batch)
to the [ranked picking service](Picking.lean). Each staged ticket supplies one
assignment and one line, with a shared checkpoint.

For a typed query over the fulfillment entities, build
[Availability](Availability.lean) with `lake build Examples.Proofs.Availability`.
Try the [catalog example](../README.md#query-a-typed-entity-catalog) to inspect
a projected order and reservation availability on the same snapshot.
[Demand](Demand.lean) adds named parameters, grouping and correlated queries.
[Stock coverage](../README.md#join-grouped-demand-to-stock) then joins those
groups to inventory and preserves missing items.
Follow the [worked example](../README.md#group-rows-and-correlate-subqueries)
or build its checks with `lake build Examples.Proofs.Demand`.
[ActiveDemand](ActiveDemand.lean) exports the grouped query for [PostgreSQL and SQLite](../../rust/AGGREGATES.md).
[ReservationPage](ReservationPage.lean), [StockPage](StockPage.lean) and
[DemandPage](DemandPage.lean) export [keyset pages](../design/Storage.md#relational-pagination)
over reservations, joined stock and grouped demand. Each ordering field
is paired with its own typed `after` parameter in [Demand](Demand.lean).
[ReservationAvailability](ReservationAvailability.lean) demonstrates [SQL and mixed placement](../../rust/PLACEMENT.md).
[Queries](Queries.lean) exports order coverage for the [Rust query runner](../../rust/README.md#run-a-catalog-query).

[OrderQueries](OrderQueries.lean) serves order coverage and active demand
on HTTP and calls the same queries from sequential and parallel workflow
guards. `review` handles empty, single and multiple groups. `planPicks`
reuses one read for a capacity check and [slot assignments](Shared/Picking.lean).
`packOrder` processes individual reservations with
[`partition by line.sku`](../../rust/DATABASES.md#pack-repeated-skus-in-order)
so repeated SKUs update their slots in order.
[DurablePacking](DurablePacking.lean) uses that same
[workflow](Shared/Packing.lean) with a [restartable journal](../../rust/DURABLE.md).
[CancellablePacking](CancellablePacking.lean) adds an explicit release workflow
for [PostgreSQL cancellation](../../rust/DURABLE.md#cancel-and-compensate-a-keyed-parent).
Compare `packOrder` (one commit per batch) with
[`packByChild`](../../rust/DURABLE.md#execute-a-child-per-reservation)
(one typed child per reservation). Each delivery can run in a fresh Rust process.
[`confirmPacking`](../../rust/DURABLE.md#suspend-a-child-until-a-scan)
adds a checkpoint, a timer and a scan deadline to each child.
Follow the [SQLite and PostgreSQL guide](../../rust/DATABASES.md#serve-a-linked-application)
for a runnable example.

[DurableChildRecord](DurableChildRecord.lean) returns a typed quote by
projecting nested fields and a computed count or forwarding an existing
record. The parent sums the line items and invokes a pricing child with
the total. In the same deployment, `firstQuote` selects one review and
`compareQuotes` compares two winners from three independent reviewers.
`crossCheck` runs a pricing calculation and an independent review. Each
projects a different result into the same summary before comparison.
`firstEstimate` races these two workflows for a single summary.

[DurableChild](DurableChild.lean) invokes a private review workflow with a
computed quantity and a mandatory lifetime. Approval and rejection are
typed decisions. Failure, cancellation and forced termination have their
own continuations.

[DurableGuarded](DurableGuarded.lean) accepts a quote for the requested order,
then checks a payment against the recorded amount and the order fee. Both
waits compute absolute deadlines.

[DurableSettlement](DurableSettlement.lean) reconciles a payment during
cancellation. A confirmed authorization supplies a typed receipt for a
bounded release request. A definitive refusal skips release. The `payBoth`
endpoint runs a deposit and fee together and waits for both original
requests before releasing either authorization. The `staged` endpoint
keeps receipts across reserve, dispatch and finish groups. With
`{"cents":500,"withdraw":true}` and all requests approved, it releases
finish first, then dispatch, then reserve, before returning `Withdrawn`.
The `nested` endpoint keeps the original reservation while it releases an
add-on and a provisional pair of charges. It then transfers a replacement
charge to the root. A booking refusal releases that charge and the original
reservation, visiting each receipt once.
See [compensation scopes](../../rust/RECOVERY.md#compensation-scopes).

[DurableExchange](DurableExchange.lean) shares one protocol between a caller,
an external provider and a receiving workflow. See [typed requests](../../rust/RECOVERY.md#typed-outbound-requests)
for deadline, replay and delivery behavior.

[DurableSignals](DurableSignals.lean) routes a bound notice to `input.destination`.
[DurableInbound](DurableInbound.lean) uses `when input.eligible` to guard a request,
then branches on `notice.approved` and replies through `ticket.reply`.
See [bounded waits](../../rust/RECOVERY.md#bounded-awaitmatch) for arbitration and deadlines.

| Example | Run | What to inspect |
| --- | --- | --- |
| [Fleet](Fleet.lean) | `cohesive dev` | Guards, ordered emissions and compatible live reload |
| [Orders](Orders.lean) | `cohesive dev Examples/Orders.lean` | Order submission and enum wire tokens |
| [OrderService](OrderService.lean) | `cohesive dev Examples/OrderService.lean` | Create a draft, read its public fields and submit it in one local scope |
| [Fulfillment](Fulfillment.lean) | `cohesive dev Examples/Fulfillment.lean` | Typed release commands, events, outcomes and partitioned references |
| [Inventory](Inventory.lean) | `cohesive dev Examples/Inventory.lean` | Projected reads, reserve, release, stock bounds and compensation on the same row |
| [Store](Store.lean) | `cohesive dev Examples/Store.lean` | Two roots, multiple commands and queries, parallel checks, compensation, HTTP and JSON Lines |
| [Stock](Stock.lean) | `cohesive dev Examples/Stock.lean` | Named refinements, validation and invariant preservation |

For a source checkout, first run `bash rust/package.sh` at the repository root,
then `cd lean` and `export PATH="$PWD/../rust/target/release:$PATH"`.
For an extracted SDK, run `export PATH="$PWD/bin:$PATH"` from its root.

```sh
cohesive verify Examples/Stock.lean
cohesive build --browser Examples/Stock.lean stock.cohesive
cohesive types stock.cohesive
cohesive-runtime run stock.cohesive
```

The service binds to loopback by default. From another terminal, try

```sh
curl -i -H 'Content-Type: application/json' \
  -d '{"low":2,"high":5,"notify":[{"name":"Jo"}]}' \
  http://127.0.0.1:8787/stock/ready/limits
```

Run `cohesive dev Examples/Fulfillment.lean` for the reservation example.
Each partition has its own `r1`. Try the same call twice, then change `west` to `east`.

```sh
curl -i -H 'Content-Type: application/json' \
  -d '{"reason":"OrderCancelled"}' \
  http://127.0.0.1:8787/partitions/west/reservations/r1/mark-released
```

The first call returns HTTP 200 with `Marked` and one event containing the
partition, reservation ID, order ID, SKU, quantity and reason. A repeat returns HTTP 409
with `AlreadyMarked` and no events. The other valid reason is `ReservationExpired`.
An absent or unknown reason returns HTTP 422 at `/reason`. The operation returns
the order and inventory keys without modifying those entities.

## Run one catalog through two protocols

[Store](Store.lean) declares `fulfill : Workflow FulfillmentRequest FulfillmentResult`.
Its `quantity : Units` field supplies the amount for reservation and for
release in the `else do` block. Zero gives a 422 `quantity.positive` error
before the order lookup. Six against five available gives `Unavailable`. Compile
once, then run the JSON Lines adapter from the SDK directory.

```sh
cohesive build --browser Examples/Store.lean store.cohesive
cohesive-runtime stdio store.cohesive <<'EOF'
{"method":"create"}
{"method":"ready","body":{"order":"1","sku":"sku1"}}
{"method":"fulfill","body":{"order":"1","sku":"sku1","quantity":2}}
{"method":"fulfill","body":{"order":"1","sku":"sku1","quantity":2}}
{"method":"stock","id":"sku1"}
EOF
```

This fresh adapter assigns ID `1`. Each output line contains `revision`,
`status` and `body`. The `ready` workflow checks order and stock existence
in parallel. `Present` guarantees neither a reservation nor a consistent
snapshot across both roots. The first fulfillment submits the order and reduces
stock from five to three. Repeating it reserves two more, encounters the
already submitted order, then releases two. The final stock is three.
This is compensation. No durable request receipt or deduplication is involved.

Start a fresh HTTP instance with `cohesive-runtime run store.cohesive`.
In another terminal try the same workflow and both point reads.

```sh
base=http://127.0.0.1:8787
curl -i -X POST "$base/orders"
curl -i -H 'Content-Type: application/json' -d '{"order":"1","sku":"sku1"}' "$base/ready"
curl -i -H 'Content-Type: application/json' -d '{"order":"1","sku":"sku1","quantity":2}' "$base/fulfill"
curl -i "$base/orders/1"
curl -i "$base/inventory/sku1"
```

The protocols share definitions and the same Rust dispatcher. Each process
has its own in-memory state. Use `cohesive dev Examples/Store.lean` to
exercise HTTP reloads. Run `lake env lean --run Examples/Store.lean fixtures`
to inspect the Lean decisions. This example intentionally exposes a stock
adjustment for testing and does not implement the full benchmark API.

## Resume a shipment across restarts

The [shipping workflow](Shared/Shipping.lean) declares
`ship : Workflow ShippingRequest Result`. It requests a shipment, then
publishes a receipt and waits for a delivery notice in parallel. Its
[Lean `do` block](../README.md#compose-scheduled-effects-with-lean-do) binds
the receipt and lets the compiler derive the continuation graph. The
[entry point](Scheduled/Shipping.lean) compiles the schedule or exports
reference traces. From the SDK root on Unix, run the following commands.
Each invocation starts a fresh Rust process. The shell plays the external
adapter, including recording time in milliseconds.

```sh
cohesive schedule Examples/Scheduled/Shipping.lean shipping.cohesive
state=$(mktemp -d)
resume_shipping() {
  cohesive-runtime resume shipping.cohesive "$state" shipment42
}

start=$(echo '{"record":{"id":"begin","action":{"start":{"order":"42","dueAt":100}}}}' | resume_shipping)
echo "$start"
revision=$(echo "$start" | python3 -c 'import json,sys; print(json.load(sys.stdin)["revision"])')

record_shipping() {
  printf '{"revision":"%s","record":{"id":"%s","action":%s}}\n' "$revision" "$1" "$2" | resume_shipping
}
record_shipping booking '{"settle":{"case":"accepted","receipt":"tracking42"}}'
record_shipping notice '{"delivered":{"contract":{"id":"shipping/delivered","revision":1},"at":99}}'
echo null | resume_shipping
record_shipping sent '"published"'
```

After booking, `pending` contains a publication and a wait. The notice
leaves publication outstanding. Reading with `null` recovers that same
work. The last call returns `Confirmed` and an empty list. Retrying
`sent` with the same action returns the current state without a new record.

To try timeout, start a fresh instance and use
`record_shipping timeout '{"clock":100}'` in place of the notice. After
publication the outcome is `Expired`. To try cancellation after booking,
send `record_shipping stop '"cancel"'` and then
`record_shipping done '{"finalize":"cancelled"}'` to report the child result.
No carrier or child service runs automatically. See the
[journal contract](../../rust/README.md#scheduled-process-journal) for
correlation, storage and retry guarantees.

## Create and submit an order

Run `cohesive dev Examples/OrderService.lean`. In another terminal, create a draft
and use the returned ID for both reads and direct submission.

```sh
base=http://127.0.0.1:8787
id=$(curl -fsS -X POST "$base/orders" | python3 -c 'import json,sys; print(json.load(sys.stdin)["id"])')
curl -i "$base/orders/$id"
curl -i -X POST "$base/orders/$id/submit"
curl -i -X POST "$base/orders/$id/submit"
```

Creation returns 201. The read shows `Draft`. The first submit returns 200
with the same ID and `Submitted`. The second returns 409 with
`{"code":"OrderNotDraft"}`. Unknown IDs return 404. Both POSTs expect an
empty body. Neither reserves stock. Each create is a new request, including
a retry after a lost response. Restarting discards this in-memory collection.

## Reserve and compensate

Run `cohesive dev Examples/Inventory.lean`. Both commands use the same in-memory
inventory row. The `west` seed starts with five units. The first request leaves
three and the second restores five.

```sh
for change in Reserve Release; do
  curl -i -H 'Content-Type: application/json' \
    -d "{\"change\":\"$change\",\"quantity\":2}" \
    http://127.0.0.1:8787/partitions/west/inventory/sku1/adjust
  curl -i http://127.0.0.1:8787/inventory/sku1
done
```

The GET projects only `sku` and `available` from the current west row.
Run `lake env lean --run Examples/Inventory.lean reads` for the initial
Lean results for a found and a missing key.

Try reserving six in `west` or releasing one in `east`, which starts at
capacity. Both requests return 409 without changing the row. See the
[proofs](Proofs/Inventory.lean) and run
`lake env lean --run Examples/Inventory.lean fixtures` for the full traces.
This command uses a typed
`change` field to select reserve or release. It does not check reservation
ownership or prevent duplicate releases.

## Lean reference examples

Use `lake build Examples` and `import Examples` to explore [dispatch](Proofs/Dispatch.lean),
[nested objects](Proofs/Nested.lean), [mappings](Proofs/Mapping.lean) and
[Datalog](Proofs/Datalog.lean). These proofs cover a wider language than
the Rust interpreter currently accepts.

[LoadSearch](LoadSearch.lean) maintains ordered stops and optional
Facility enrichment from PostgreSQL and MongoDB. See the
[native CDC walkthrough](../design/NativeCdc.md) for provisioning,
polling and recovery using [LoadSearchCdc](LoadSearchCdc.lean).

## Adding an application

Define an `Application` and call `app.exportVerified` in `main`.
Put its `.lean` entry in this directory and keep proof-only modules
under `Proofs/`. Put shared declarations under `Shared/`, such as
[OrderStatus](Shared/OrderStatus.lean). The CLI builds imported modules
at startup. Restart the watcher after editing shared files. The package script builds each top-level entry using its
lowercase filename stem. Reserve stdout for the verified model. Supply a
`fixtures` mode with deterministic Lean results and exercise it against
the relevant native and browser interpreters. For example, run
`lake env lean --run Examples/Stock.lean fixtures`.
