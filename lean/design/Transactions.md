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
the scope keeps the existing per-step commit behavior. The first adapter
requires a single PostgreSQL authority, receipt-backed entities, host-local
admission and a finite serial process. The compiler rejects suspended or
parallel work, external interactions, child orchestration, finalizers and
journal recovery in this profile. A durable receipt for a committed attempt
does not guarantee recovery of a request still in a host-local queue.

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
Serialization failures and deadlocks surface to the caller. Retry an entire
attempt with stable identity, never a single failed step.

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
