# Transaction scopes

A process chooses which operations must commit together. An import chooses
which rows must commit together. Both use the same [isolation demand](../Cohesive/Portable/IR.lean)
and [PostgreSQL transaction constructor](../../rust/src/host/postgres/atomic.rs).
Recovery is a separate policy.

## Process attempts

[Atomic fulfillment](../Examples/Atomic.lean) declares one serializable
transaction per invocation. A failure after reserving stock needs no compensating
release because the reservation remains provisional.

```lean
def atomicFulfill : Workflow Request Outcome :=
  Workflow.atomic .serializable <|
    workflow "fulfillment/submit" 4 fun input => do
      require exists orderSummary(input.orderId) else .missing
      require exists stockSummary(input.sku) else .unknown
      require 1 <= input.quantity else .invalid
      require call takeStock(input.sku) { quantity := input.quantity } else abort .insufficient
      require call submit(input.orderId) {} else abort .rejected
      require call recordLine(input.orderId) {
        orderId := input.orderId, sku := input.sku, quantity := input.quantity
      } else abort .conflict
      require exists byId(input.orderId) else abort .failed
      require exists submitted { orderId := input.orderId } else abort .failed
      return .reserved
```

The terminal instruction controls publication. Outcome strings have no
special meaning. In particular, **`else .rejected` is a normal return**.
Use `else abort .rejected` to discard prior changes when a task declines.

| Path | State, events and receipts | Caller |
| --- | --- | --- |
| Normal return, including a handled decline | Commit with the invocation claim and outcome | Declared result |
| Explicit abort | Roll back, including the claim | Declared result |
| Missing command subject, invalid data or adapter fault before commit | No new effects | Error |
| Cancellation before commit | Drop the transaction and roll back | Interrupted |
| Lost commit acknowledgement | Commitment unknown | Reconcile using the same invocation ID and input |

Admission checks all branches. A process can use predicates, point existence
reads, relational existence checks and declared commands, including creation.
A missing point read selects the negative branch. A command targeting an
unexpectedly missing subject fails the attempt. Reads and writes borrow the
same connection. The stock and order changes, creation, command receipts
and terminal result become visible together. The Lean reference interpreter
`Workflow.runAtomic` models one attempt on a private copy of state. Live
isolation and cancellation require the PostgreSQL tests.

The operation reference, revision and isolation participate in the portable
definition. A scoped process adds the `atomic-workflows` capability. Omitting
the scope keeps the existing per-step commit behavior. Whole-attempt execution
requires a single PostgreSQL authority, receipt-backed entities, host-local
admission and a finite serial process. The compiler rejects suspended or
parallel work, external interactions, child orchestration, finalizers and
journal recovery in this profile. A durable receipt for a committed attempt
does not guarantee recovery of a request still in a host-local queue.

## Multiple transactions in one workflow

[Scoped fulfillment](../Examples/Scoped.lean) commits a reservation before
attempting the order update. This separation makes the reservation observable
even if the order update later fails. Use the whole-workflow example above
when that intermediate state would violate an invariant.

```lean
    atomic .snapshot do
      require 1 <= input.quantity else abort .invalid
      require exists stockSummary(input.sku) else abort .unknown
      require call takeStock(input.sku) { quantity := input.quantity } else abort .insufficient

    atomic .serializable do
      require call recordLine(input.orderId) {
        orderId := input.orderId, sku := input.sku, quantity := input.quantity
      } else abort .conflict
      require exists byId(input.orderId) else abort .failed
      require call submit(input.orderId) {} else abort .rejected
    else reason => do
      require call putBack(input.sku) { quantity := input.quantity } else .failed
      return reason
```

- Reaching the end of the block commits its changes and receipts. Only
  then can the next statement run. Ordinary steps outside a block retain
  their individual publication boundaries.
- A normal workflow exit such as `else .rejected` commits the open block
  and terminates the workflow. A predicate or task can instead use
  `else abort .rejected` to roll it back. An unhandled abort terminates the
  workflow with that typed outcome.
- A block's optional `else reason => do` runs **after** rollback. The
  reason is a case of the workflow result enum. The handler terminates the
  workflow and may start a fresh transaction. Here `putBack` explicitly
  compensates a previously committed reservation. An adapter error,
  cancellation or failed commit bypasses this handler.
- The compiler links both branches, including handlers. The IR stores the
  isolation, body and success continuation. A rollback edge carries the
  exact reason and a handler specialized to that case. The handler's
  commands have their own receipt slots and do not acquire locks in the
  interrupted block. Every scope appears under `atomicWorkflows` in
  `inspect-infra` in traversal order.
- Each block in a finite serial program has one storage authority.
  [Independent blocks](#independent-blocks) require the receipt journal.
  Suspension, external calls, nested
  transactions, loops and parallel branches are outside this profile.

### Claims and interrupted execution

The [C# binding](../../src/Cohesive.Processes/Execution/AtomicProcessBinding.cs)
and `Workflow.atomic` cover a whole invocation, including the claim and result.
A lexical transaction covers only its body. Both reuse the same transaction
and step execution code.

With host-local admission a lexical workflow claims its instance before
the first step and records its result separately. A completed invocation
returns its result on retry with the same identity and input. A fault can
leave a committed prefix and an incomplete claim. Resubmission then reports
that recovery is required. Reconcile against stored receipts first. A new
ID could repeat a committed reservation.

With `processes := .postgres database` the [journal](../../rust/RECOVERY.md#atomic-blocks-and-sagas)
retains each block's decision in the same transaction as its changes.
Choose `durability := .required` to reject a deployment without automatic
recovery. Recovery continues the original attempt. A new attempt could
repeat committed work. Whole-invocation transactions still require host-local
admission.

The [Lean checks](../Examples/Proofs/Atomic.lean) exercise the commit and
abort edges using a provisional command trace. The
[PostgreSQL tests](../../rust/src/host/postgres/atomic_tests.rs) also check
the stored prefix after cancellation or a forced constraint violation.
The reference interpreter returns an error without state on adapter faults.

## Structured compensation

[Durable fulfillment](../Examples/Shared/Saga.lean) ends in a `saga do` block.
The following shorter version shows a reservation and a final submission.

```lean
saga do
  atomic .snapshot do
    require call takeStock(input.sku) { quantity := input.quantity } else abort .insufficient
  compensate do
    require call putBack(input.sku) { quantity := input.quantity } else abort .failed

  atomic .serializable do
    require call submit(input.orderId) {} else abort .rejected
  return .reserved
```

Each pair declares two independently committed transactions. A correction
inherits its forward isolation unless overridden with e.g.
`compensate atomic .readCommitted do`. Each body must execute a command on
success. Guards and commands use explicit `else abort` outcomes. The last
transaction may omit a correction when success leads directly to a return.
An explicit terminal `abort .rejected` after paired steps also starts recovery.

1. Only a committed forward block earns a correction. A refusal discards
   provisional changes in that block.
2. A later abort runs earned corrections in reverse order. Success preserves
   the original abort reason. A normal return completes the saga.
3. A refused correction rolls back its own changes and ends with its declared
   intervention outcome. In the full example, if releasing the reservation
   line fails, stock stays reserved for reconciliation. Earlier corrections
   cannot safely proceed. Already published effects remain observable.
4. A lost worker or failed database publication leaves the invocation pending.
   Replaying committed decisions reconstructs the outstanding corrections.
   A transient storage failure does not select a business rejection.

The compiler derives required durability and the `saga-compensation` capability.
The [Lean trace checks](../Examples/Proofs/Saga.lean) and [PostgreSQL tests](../../rust/src/host/postgres/saga_tests.rs)
exercise refusal, reverse order and intervention on the same workflow.
These rules follow the C# [compensation graph](../../src/Cohesive.Processes/Authoring/CompensationGraph.cs)
and [scope tests](../../src/Cohesive.Tests/ExecutionKernel/ProcessCompensationScopeTests.cs).
This first interpretation supports serial entity transitions with inputs
known at admission. External confirmations need typed receipts and a way
to reconcile uncertain effects. Nested or parallel compensation and
[cooperative cancellation](../../src/Cohesive.Tests/ExecutionKernel/ProcessCancellationCompensationTests.cs)
remain separate work. Dropping a worker means resume the same attempt.

### Independent blocks

The [PostgreSQL deployment](../Examples/Saga.lean) and
[mixed deployment](../Examples/MixedSaga.lean) use the same application.
Only the infrastructure changes.

```lean
def mixedSaga := realize sagaService { mixedInfra with
  id := "fulfillment/mixed-saga"
  processes := .postgresWithReceipts database
  admission := sagaInfra.admission }
```

[Storage placement](../Examples/Shared/MixedInfra.lean) assigns inventory to
Cosmos DB and keeps orders and reservation lines on PostgreSQL. The compiler
checks the forward and corrective blocks separately. The mixed
`inspect-infra` report pairs each `atomicWorkflows` entry with the resource
at the same index in `atomicResources`.

| Slot | Block | Resource |
| --- | --- | --- |
| 0 | Take stock | inventory |
| 1 | Return stock | inventory |
| 2 | Check absence and create the line | primary |
| 3 | Release the line | primary |
| 4 | Check the line and submit the order | primary |

PostgreSQL can keep multiple reads and writes provisional. The current Cosmos
adapter supports one command on an existing item, with success advancing and
refusal aborting. A single conditional replacement checks the version read by
the transition and commits the outcome with its receipt. This supplies the
block's isolation over that item under the [adapter assumptions](../../rust/RECOVERY.md#recovery-across-independent-authorities).
It supplies no snapshot across blocks. A guard inside the transition can
inspect the item. A separate read in the same remote block is unsupported.
Consent to independent scans outside transactions cannot authorize a
cross-store join inside one.

On a declined submission the runtime releases the line in PostgreSQL before
requesting the stock correction in Cosmos. An unknown publication outcome
leaves the workflow pending. [Receipt reconciliation](../../rust/RECOVERY.md#independent-saga-participants)
determines which effects committed. Neither compensation nor a retry can
infer this from current stock.

## Installed-store imports

[Batching example](../Examples/Batched.lean)

```lean
def batchedStock := dataImport {
  atomic .batch 2 isolation .snapshot
  sources { lines : collection ReservationInput }
  invoke takeStock from lines as line on line.sku occurrence line.id {
    quantity := line.quantity
  }
}
```

Use one policy per document. Omission means `.document` and
`.readCommitted`. Provisioning with `seed` has its own protocol and rejects
a transaction clause. The import policy travels with each mapping in the
deployment fingerprint. Both compilers reject inconsistent policies.

| Clause | Unit of commitment |
| --- | --- |
| `atomic .document` | Every operation in the document |
| `atomic .row` | One operation |
| `atomic .batch 100` | Up to 100 consecutive operations, including a shorter final group |
| `atomic .partition` | One root and its full ordered storage route |

Input decoding, duplicate checks, lookups, projections and command rules
run for the entire document before publication. A malformed last row causes
zero writes. Batch sizes are positive integers below 2⁵³ and must fit the
host index size. Operations follow linked application root order and input
array order. Partition groups follow first encounter and retain row order
within each group. Interleaved rows can move across other groups. With
scope-only placement, a root has one partition. Identity placement groups
repeated operations on the same subject. Changing placement can therefore
change the units of commitment for `.partition`.

Every unit checks the store pin and local guarantees, takes its own locks
and commits independently. A refusal or fault stops the import. A diagnostic
reports the failing unit and number of preceding acknowledged commits.
References in a whole-row write must resolve inside that unit or in the
already committed store. A future unit cannot satisfy them. A retry of
`invoke` reuses per-occurrence receipts. Reconcile partial `insert` and
`upsert` imports before retrying. There is no background cursor. The input
document still fits in memory even when transactions are small.

## Isolation and realization

| Lean demand | PostgreSQL setting | Observation |
| --- | --- | --- |
| `.readCommitted` | READ COMMITTED | Each statement sees a fresh committed snapshot |
| `.snapshot` | REPEATABLE READ | A single snapshot, with write skew possible |
| `.serializable` | SERIALIZABLE | Committed attempts must admit a serial order |

All levels see the attempt's own writes. The serving session default remains
read committed. Each scope sets its own isolation before its first query.
The keyed serialization protocol requires a fresh read after the advisory
lock is acquired. Waiting for that lock can already establish a transaction
snapshot. This first deployment profile conservatively rejects fixed snapshots
on applications with serialized roots. It never silently reduces isolation.
In host-local execution, serialization failures and deadlocks surface to
the caller. Retry a whole-workflow transaction with stable identity. For
multiple blocks, follow the incomplete-claim rule above. A journal worker
retries the unpublished block under the original invocation identity.

## C# reconciliation

The C# [process definition](../../src/Cohesive.Processes/IR/ProcessDefinition.cs),
[atomic binding](../../src/Cohesive.Processes/Execution/AtomicProcessBinding.cs)
and [PostgreSQL implementation](../../src/adapters/Cohesive.Adapters.Postgres/PostgresAtomicProcess.cs)
establish exact isolation, participant binding before execution and rollback
on disposal. The [C# tests](../../src/Cohesive.Tests/Postgres/PostgresAtomicProcessTests.cs)
cover provisional creation and cross-entity observation. Rust reuses its
existing workflow interpreter and conditional publication protocol. Its
trusted application scope does not implement the C# per-operation authorization
callbacks. The [staged import proposal](https://github.com/cohesivesystems/cohesive/pull/1019)
couples each committed command to cursor advancement. Here the input is an
offline document and an occurrence identifies one logical command.

Run [the live suite](../../rust/examples/fulfillment/scopes.py) against disposable
PostgreSQL 17 after building the Lean examples and Rust database binaries.
It exercises typed abort, cancellation while blocked, late storage failure,
replay, actual isolation, grouped imports and read-your-writes.
