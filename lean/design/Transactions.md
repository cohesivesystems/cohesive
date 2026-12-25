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

## Synchronous HTTP transactions

[Cancel remainder](../Examples/Remainder.lean) uses the same atomic process
interpreter. The path supplies a single text key. The workflow can bind an
observed row and use its fields as typed transition keys and arguments.

```lean
def cancelRemainder : Workflow Benchmark.Key Outcome :=
  Workflow.atomic .readCommitted <|
    workflow "orders/cancel" 1 fun input => do
      require exists summary(input.orderId) else .missing
      let rows ← fetch reservations { orderId := input.orderId }
      let line ← require one rows else .conflict
      require line.cancelled == 0 else .ok
      require call cancel(input.orderId) { quantity := line.quantity } else abort .conflict
      require call Benchmark.putBack(line.sku) { quantity := line.remaining } else abort .conflict
      return .ok
```

The HTTP declaration adds a result query and a closed outcome mapping.
Both the process and the query must take the same named text parameter.

```lean
.post "cancel" "/orders/{id}/cancel-remainder" (.transaction cancelRemainder balance)
  (respond { ok => 200, missing => 404, conflict => 409 })
```

- A bodyless request starts a fresh attempt. A GET can use the same binding
  with a read-only process. Both Lean and Rust reject a GET containing a
  command, even inside a singleton continuation.
- A 200 requires a normal return. The adapter runs the result query on the
  same connection before committing. Zero or multiple rows cause rollback
  and 409. A failed commit cannot publish a success response.
- A 4xx can be a normal exit before the first command. After a command,
  even a refusal can have a provisional receipt. The workflow must use
  `abort` for that exit. HTTP status never changes an authored commit to
  an abort. The response exposes the workflow outcome token as `code`.
- The order point read enlists the same serialized key as shipping before
  any observations. Each request reads current state after acquiring the
  lock. With read committed, unrelated reads can observe intervening commits.
  This model keeps the original reservation immutable. Inventory uses a
  conditional update. If another writer wins the version check, the whole
  attempt fails. The host never retries an uncertain commit automatically.
- A singleton tail runs at most once. Its receipt slots follow its prefix.
  The adapter enlists any new serialized subjects in sorted order before
  executing the tail. Ordering is local to each acquisition, so a deadlock
  across acquisitions can abort an attempt. Loops, suspension and journaled
  row captures remain outside this profile.

The [C# atomic examples](../../src/Cohesive.Processes/README.md) distinguish
a freshly applied command from a replay before crediting stock. The Lean
example reads the cancellation marker under the order lock. Its invariant
requires a positive marker to imply a cancelled order with no remaining
units. Replays still validate reservation cardinality and project the
balance. They issue no commands. This is a model-specific retry guarantee.
The bodyless binding has no client invocation ID and supplies no general
deduplication or durable admission.

The current adapter evaluates the relational plans in memory over bounded
PostgreSQL snapshots. A transaction does not imply SQL pushdown. See the
[Lean oracle](../Examples/Proofs/Remainder.lean) and the
[live PostgreSQL tests](../../rust/examples/fulfillment/remainder.py).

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

The C# [query cardinality contracts](../../src/Cohesive.Processes/README.md#exactly-one-relation-row)
distinguish an empty result, an ambiguous result and an adapter fault.
Lean selects `.empty` or `.many` from an already captured bag. A handler
can return, abort, or run a terminal sequence of local steps. It cannot
use the missing row. PostgreSQL currently acquires the bounded source
snapshot, so no two-row SQL optimization is implied.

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

## Diagnosing a workflow

Check the [workflow declaration](../Examples/Proofs/WorkflowDiagnostics.lean)
before checking infrastructure. For example, a checkpoint on the refusal
branch of a whole-attempt transaction would suspend while that transaction
is still open.

```lean
import Examples.Remainder
open Cohesive Cohesive.Portable
open scoped Cohesive.WorkflowSyntax

def refused : Workflow Benchmark.Key Remainder.Lookup :=
  Workflow.atomic .readCommitted <|
    workflow "test/refusal" 1 fun order => do
      require exists Remainder.summary(order.orderId) else do
        checkpoint
        return .missing
      return .found

#eval refused.checkScopes
```

The error points at `checkpoint` inside the refusal arm. For example, if
the statement starts on line 129 at column 9, the diagnostic begins with

```text
WorkflowDiagnostics.lean:129:9-129:19 test/refusal@1 /body/declined/checkpoint [processes.compilation.atomicScope.crossesDurableBoundary]
```

Tools can read `ScopeDiagnostic.span?` for the file name and one-based
start and end positions. Columns count Unicode characters. The end is
exclusive. The separate `source` field keeps the workflow declaration
site, which is also the fallback for workflow-wide rules and unlocated
bodies. The branch path identifies the typed operation even when two
branches share the same helper or a retry introduces a synthetic timer.

Use a separate workflow for the wait. Returning normally commits a
successful attempt, so keep an explicit abort wherever rollback is required.

`validateScopes` returns the first failure in authored branch order.
It checks the body before generated continuations, visits the forward
participant before compensation, and checks both cardinality failures
before the singleton continuation. `checkScopes` renders that same result
for preflight, linking and transaction endpoints. This check only covers
transaction structure. The linker also checks declared inputs, result cases
and operation references. Deployment checks may report a storage mismatch
first. For example, a fixed snapshot taken before waiting for an advisory
lock cannot guarantee a fresh read of a serialized entity. The compiler
preserves the requested isolation level and identifies the first conflicting
transaction, workflow or import. A paired saga step covers both its forward
and compensation blocks. A violation inside either block points to the
specific command.

As in the C# [process compiler](../../src/Cohesive.Processes/Compilation/ProcessCompilation.cs),
provenance is separate from executable nodes. Lean builds a source tree
beside each inline body and indexes resumption trees by continuation label.
Generated steps inherit the closest enclosing statement. The linker
uses these locations for task, fetch and guard checks, even when a guard
requiring overflow evidence follows a checkpoint. Whole-graph errors such
as unreachable labels retain their existing workflow-level diagnostics.
Raw Lean body replacements should replace or clear the corresponding `sites`
or `continuationSites` too. Neither map is exported. Moving statements
within a declaration preserves wire bytes. The pre-existing declaration
location still participates in the packaged artifact.

The C# [Process effect analysis](../../src/Cohesive.Processes/Compilation/ProcessEffectAnalysis.cs)
collects diagnostics by execution node. Lean reuses the durable-boundary and
external-interaction codes where the rules coincide. Its serial profile
also restricts row capture, saga registration and lexical rollback. The
[Rust planner](../../rust/src/plan/application/process.rs) independently
checks the lowered artifact. Compiler diagnostics do not enter that artifact.
