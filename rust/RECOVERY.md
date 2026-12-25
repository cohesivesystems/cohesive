# Durable fulfillment

For whole workflows, lexical blocks and import groups, see
[transaction scopes](../lean/design/Transactions.md). The PostgreSQL journal supports
individual tasks and lexical blocks. Each block has one authority.
[Independent participants](#independent-saga-participants) require the receipt journal. Whole-attempt
transactions use host-local admission.

An HTTP client can keep its original polling URL across a host crash.
The [application](../lean/Examples/Benchmark.lean) declares the minimum
lifetime of each accepted invocation. The [deployment](../lean/Examples/DurableFulfillment.lean)
chooses one executor for the catalog.

```lean
def durableFulfill : Workflow Request Outcome :=
  { fulfill with revision := 3, durability := .required }

def durableService := serviceFor 18 durableFulfill

def journalInfra : Infrastructure := { localInfra with
  id := "fulfillment/durable"
  processes := .postgres database
  admission := { capacity := 1000 } }

def durableFulfillment := realize durableService journalInfra
```

| Workflow demand | Host-local queue with accepted loss | PostgreSQL journal |
|---|---|---|
| Default lifetime and attempt policy | Allowed | Allowed |
| Required lifetime, continue original attempt | Blocked, with the exact workflow ID and revision | Allowed |
| Restart as a new attempt | Blocked | Blocked |

An application frame derives `durable-workflows` from all required workflows,
including private definitions. Omission means optional admission durability.
The linker defaults required workflows to continuing the original attempt.
The Unix journal's explicit `continueAttempt` on its own means the caller
can redeliver an activation. That journal has no automatic startup dispatcher.
The serial profile accepts an explicit continuation policy only with required
admission. Unsupported policies fail before dispatch.

The `postgres-serial/15` deployment names the journal connection. Rust
reconstructs `deployment.durableWorkflows` from the linked program for
`inspect-infra`. Selecting a different executor changes the deployment
digest. Changing a workflow's demand changes its definition fingerprint too.
The required profile blocks standalone hosts, including direct PostgreSQL
preparation without a deployment. A host-local admission loss waiver cannot
clear this diagnostic, as [proved for every declared workflow](../lean/Examples/Proofs/Benchmark.lean).

Both journal modes reject a loss waiver, asynchronous acknowledgment
and storage without durable receipts. The ordinary `.postgres` mode also
rejects remote placements. Identity and
composite placements on the coordinator are eligible. The physical component
list is part of the deployment pin. Reopening a journal with a different
route fails qualification. The PostgreSQL
interpreter admits finite workflows with bounded task groups. No extra scheduler service
or new dependency is required.

## Bounded external calls

[DurableEffects](../lean/Examples/DurableEffects.lean) uses the same serial
interpreter as durable fulfillment. After checking the order and stock it
requests a quote, publishes the confirmed receipt, then runs ordinary
transitions. The authored refusal edge ends the workflow with a failure.
Returning a timeout as a refusal would choose that edge without evidence.

```lean
let ticket ← request quoteRequest else fail .failed
emit quoted ticket
```

Build the deployment and the two handler interfaces from the repository root.

```sh
(cd rust && cargo build --locked --features databases --bins)
export COHESIVE_STORAGE_TEST_MODEL="$(mktemp)"
(
  cd lean
  lake build Examples.Shared.LocalInfra
  ../rust/target/debug/cohesive deployment Examples/DurableEffects.lean "$COHESIVE_STORAGE_TEST_MODEL"
)
rust/target/debug/cohesive effect-types rust "$COHESIVE_STORAGE_TEST_MODEL"
rust/target/debug/cohesive effect-types typescript "$COHESIVE_STORAGE_TEST_MODEL"
```

On Unix, initialize a local PostgreSQL deployment and call
[`install_effects`](SCHEDULE.md#named-transition-events) before admitting
work. Re-run installation when upgrading a previously installed queue.
This binds one retry policy for the application and enables delivery of
its named transition events too. Run one `dispatch_pending` loop alongside
effect workers using `claim_effect`, `complete_effect` and `fail_effect`.
The dispatcher skips outstanding calls. The external handler runs outside
the workflow transaction. Use the same receiver key on every delivery.

The outbox reserves ordinal zero for workflow calls. Each row records its
position, input envelope, task history length and eventual resolution.
A partial unique index permits one open call per instance. Completion
stores the confirmed result and makes the instance runnable in one update.
Restart replays task decisions and confirmed calls from the pinned entry.
The interpreter checks the history position, key, contract, payload and
result before following a continuation. A repeated acknowledgement must
match the stored result. Polling stays pending during a suspension.

### Limits of the serial profile

| Guard | Enforcement |
| --- | --- |
| Lifetime | Required durable admission and continued attempts on local PostgreSQL |
| Graph | Up to 64 continuation blocks. Only a validated recurrence can reuse a block. Other cycles, shared targets and unresolved labels fail linking. |
| Request | Whole immutable input, distinct acceptance and refusal cases, explicit failure exit, declared scope and receipt schema |
| Publication | A receipt bound on the successful path. Receipt tokens are nonempty and at most 4096 UTF-8 bytes. |
| Delivery | Leases from 1 to 60000 ms. The installed retry policy caps attempts at 64 and retries only listed failures or lost leases. |
| Deadline | Each workflow call expires 24 hours after enqueue, including retries and reconciliation. The dispatcher records engine failure on expiry. |

These are host limits for this profile. The deadline does not cancel an
in-flight provider call. A parked request may be resolved with
`reconcile_result` only after confirming the receiver outcome and before
expiry. Expired rows remain inspectable for operator follow-up. Named
transition events do not hold up workflow completion.

This profile disallows arbitrary cycles, child calls and transaction scopes in workflows
with suspensions. Task groups can run before and after a suspension. It provides no
implicit compensation. Keep irreversible effects behind explicit business
guards and idempotent receivers.

To run the integration test, set `COHESIVE_STORAGE_TEST_URL` to a fresh,
disposable PostgreSQL 17 database and retain the deployment path above.

```sh
(cd rust && cargo test --locked --features databases --lib live_serial_effects -- --ignored)
```

## Native recurrence

[DurableRecurrence](../lean/Examples/DurableRecurrence.lean) uses one
`RepeatAcrossActivation` body independent of its budget. Each admitted
repeat ends the current dispatch. A new dispatch can execute the next
body without an external worker or timer.

```lean
iterate acrossActivations (policy maximum unchanged) exhausted .exhausted stalled .stalled do
  require exists stockSummary(item.sku) else .declined
  require call takeStock(item.sku) { quantity := 1 } else .declined
return Result.member "complete"
```

**Count repeat decisions separately from body executions.** With carried
state the runtime binds the initial value and enters the body immediately.
Without state it checks the guard first. A repeat limit of two therefore
permits three body executions with state and two without. Each command
commits independently, including before exhaustion or stalling.

At a returning decision, evaluate the next state first, then the guard.
Both use the current bindings. A failed next-state expression fails the
task even when the guard would have completed the workflow.

1. A false guard completes, even at the limit.
2. A spent repeat budget selects the exhaustion exit.
3. Evaluate progress against the same bindings. The first observation or a changed value resets the unchanged count to
   zero. Exceeding the unchanged allowance selects the stall exit.
4. Record the next state, observed progress, unchanged count, repeat count
   and history position. Resume the same named body on the next activation.

The local Unix PostgreSQL profile admits one entry recurrence, one body
of serial tasks and predicates, and distinct terminal completion, exhaustion
and stall blocks. A body can exit early. Every return to the decision must
match its full policy and targets. The body can suspend for a scoped request.
Other nested suspensions, joins and atomic scopes are unsupported. Choose 1–64 repeats and an unchanged
allowance from zero through one less than the repeat budget. The guard must be Boolean.
State and progress may use direct paths or [scalar expressions](#recurrence-expressions).
The [pre-test loop](#bounded-iteration) retains its separate semantics.

Install the effects journal and use one dispatcher. Each completed internal
cut occupies ordinal zero in the existing outbox. Replay checks the captured
values and task prefix before starting a new occurrence. Each repeat advances
the receipt range by the compiled task count. Graph size stays fixed, while
journal storage and replay work grow with executed steps.

Set `COHESIVE_STORAGE_TEST_URL` to a fresh disposable PostgreSQL 17 database
and run from the repository root with the database-enabled CLI built.

```sh
export COHESIVE_STORAGE_TEST_MODEL="$(mktemp -d)/recurrence.cohesive"
(cd lean && lake build Examples.DurableRecurrence && ../rust/target/debug/cohesive deployment Examples/DurableRecurrence.lean "$COHESIVE_STORAGE_TEST_MODEL")
(cd rust && cargo test --locked --features databases --lib live_native_recurrence -- --ignored)
```

See the [process inventory](../lean/design/ProcessParity.md) for the other targets.

### Recurrence expressions

[DurablePolicy](../lean/Examples/DurablePolicy.lean) reserves increasing
quantities. With offset zero, ceiling three and twenty units available,
it reserves one, two and three units. The two checkpoints carry quantities
two and three, with projected stock balances of nineteen and seventeen.

```lean
initial := policyExpr% (item.offset + 1)
next := policyExpr% (units + 1)
```

```lean
continueWhen := policyExpr% (units + 1 <= item.ceiling && units + 1 <= remaining - units)
progress := policyExpr% (remaining - units)
```

Initialization and stateless policies can read workflow input. A returning
stateful policy can also read the current scalar state and captures present
on every returning path. Arithmetic uses checked signed 64-bit integers.
Accepted request receipts remain opaque. Only the next state survives a cut.

Use a fresh database as above to check recovery after the second reservation.

```sh
export COHESIVE_STORAGE_TEST_MODEL="$(mktemp -d)/policy.cohesive"
(cd lean && lake build Examples.DurablePolicy && ../rust/target/debug/cohesive deployment Examples/DurablePolicy.lean "$COHESIVE_STORAGE_TEST_MODEL")
(cd rust && cargo test --locked --features databases --lib live_policy_expressions -- --ignored)
```

### Captured values

[DurableBindings](../lean/Examples/DurableBindings.lean) passes a stored
point-read result to a later transition across a durable timer.

```lean
capture remaining := available from exists stockSummary(item.sku) else .missing
sleepUntil item.dueAt
forward takeStock(item.sku) { quantity := remaining } else .declined
return .complete
```

Lean lowers a projected task to `performInto`. Its success edge uses the
existing `Continuation.output` binding and its absence edge names an exit.
The linker derives the scalar contract from the selected field. Rust checks
the schema ID and revision against the operation and resolves each `bound`
argument through a process value path. Older inline `Task.capture` packages
use the same checks with a contract inferred from the pinned operation.

The environment belongs to one serial path. Each name is assigned once
and is visible only after its producer succeeds. Local transfers consume
a continuation block and add no journal records. Replay reconstructs the
environment from task history and accepted settlements. A receipt retains
its schema and can authorize publication. A plain text projection cannot.
A receipt cannot be passed as an ordinary text argument.

`forward` supplies named scalar arguments to a transition. The subject key
still comes from the admitted input. Missing names, incompatible types,
invalid field paths and use inside a fork or transaction fail linking. The host
validates the assembled command against its refinements before dispatch.
A permanent refinement error fails the invocation. An ordinary business
rejection follows the declared `else` arm.

[DurableResults](../lean/Examples/DurableResults.lean) checks inventory,
waits for an inspection receipt and attempts a reservation. The recurrence
uses the observed quantity as progress, the ticket as its next state and
the command's applied flag as its continuation predicate.

```lean
iterate acrossActivations policy exhausted .exhausted stalled .stalled do
  capture remaining := available from exists stockSummary(item.sku) else .missing
  capture ticket := request inspect else fail .declined
  capture reserved := applied from call takeStock(item.sku) { quantity := 1 } else .missing
return .complete
```

A policy selects each scalar by name, for example
`continueWhen := {binding := "reserved"}`. A stateful recurrence executes
its first body before consulting these values. A stateless entry cannot
reference a value that the body has yet to produce.

| Producer | Selected value | Missing or negative result |
| --- | --- | --- |
| Point projection | One declared Boolean, integer or text column | Missing row follows the fallback |
| Transition | Boolean `applied` or text `outcome` from the receipt | Missing subject follows the fallback. A rejection binds `false` or the rejection token |
| Scoped request | Opaque receipt and optional [structured reply](#structured-request-replies) on acceptance | Refusal follows the failure edge |

Lean checks the query selector against the projection. Rust checks the
binding names, scalar types, receipt contracts and availability on every
path back to the decision before admission. A repeat clears the local names.
Only the selected next state carries forward. The scoped request still sends
the immutable workflow input. Recurrence expressions use the same
scalar evaluator as command arguments.

At most 64 combined request and repeat records may be needed along any path,
including requests during state initialization. Each completed capture adds
one optional scalar or record to the existing task history. A present
`false` and an absent value are distinct. Replay checks the slot and type, reuses
the recorded value and checks the recurrence checkpoint. Uncaptured tasks
keep their original history format. Task observations and confirmed
receipts remain in PostgreSQL for the lifetime of the retained invocation.

With a fresh disposable database and the same environment as above, run

```sh
export COHESIVE_STORAGE_TEST_MODEL="$(mktemp -d)/results.cohesive"
(cd lean && lake build Examples.DurableResults && ../rust/target/debug/cohesive deployment Examples/DurableResults.lean "$COHESIVE_STORAGE_TEST_MODEL")
(cd rust && cargo test --locked --features databases --lib live_typed_results -- --ignored)
```

To test forwarding on a fresh database, run

```sh
export COHESIVE_STORAGE_TEST_MODEL="$(mktemp -d)/bindings.cohesive"
(cd lean && lake build Examples.DurableBindings && ../rust/target/debug/cohesive deployment Examples/DurableBindings.lean "$COHESIVE_STORAGE_TEST_MODEL")
(cd rust && cargo test --locked --features databases --lib live_continuation_bindings -- --ignored)
```

The test records 3 units, changes inventory to 5 during suspension and
interrupts execution after the command commits. Recovery leaves 2 units.

### Structured results and expressions

[DurableStructured](../lean/Examples/DurableStructured.lean) uses the same
continuation output to bind a record. The source operation and revision pin
its shape. The local handle exists only after a present observation.

```lean
let stock ← captureRecord exists stockSummary(item.sku) else .missing
sleepUntil item.dueAt
requireBound stock.sku == item.sku && item.keep <= stock.available else .declined
let decision ← captureRecord call takeStock(item.sku) {
  quantity := stock.available - item.keep } else .missing
sleepUntil item.verifyAt
requireBound decision.applied && decision.outcome == "Reserved" else .declined
return .complete
```

A point read supplies exactly its declared projection. A transition supplies
`applied` and the declared `outcome` token, including a rejected decision.
The entity snapshot, emissions and receipt stay outside this expression
environment. The host checks the stored fields and outcome on replay.

Use `requireBound` for a guard, `forward` for a command with a rejection
edge, or `captureRecord call` to inspect the decision. Expressions support
Boolean, text and integer fields, equality, integer comparison with `<=`,
short-circuit `&&` and `||`, conditional selection, addition and subtraction.
The Rust linker resolves paths against the bindings visible at each use and
the immutable request. The shared evaluator checks signed 64-bit arithmetic.
Overflow fails the invocation before dispatch. An unselected conditional
arm cannot cause overflow.

Point and decision records are flat. A scoped request can return a nested
record. Each binding stays within its serial continuation.

To test both waits on a fresh PostgreSQL database, run

```sh
export COHESIVE_STORAGE_TEST_MODEL="$(mktemp -d)/structured.cohesive"
(cd lean && lake build Examples.DurableStructured && ../rust/target/debug/cohesive deployment Examples/DurableStructured.lean "$COHESIVE_STORAGE_TEST_MODEL")
(cd rust && cargo test --locked --features databases --lib live_structured_results -- --ignored)
```

The test records 5 units with a request to keep 2. Inventory changes to 8
during the wait. After an interruption between command commit and journal
append, the host recovers the decision and leaves 5 units in inventory.

### Structured request replies

[DurableReply](../lean/Examples/DurableReply.lean) uses an accepted quote
to determine the quantity to reserve. A refusal ends the workflow.
An accepted quote with zero or multiple lines follows the decline edge.

```lean
let response ← requestRecord inspect Reply else fail .refused
requireBound response.quote.approved && (response.lines |>.length) == 1 &&
  atRow(response.lines, 0, sku) == item.sku &&
  (response.lines |>.all (·.units >= 1)) &&
  (response.lines |>.map (·.units) |>.sum) == response.quote.quantity else .declined
forward takeStock(item.sku) { quantity := response.lines |>.map (fun line => line.units) |>.sum } else .declined
```

The request ID and revision pin the reply layout. The accepted edge binds
the public value through its continuation output. The separate receipt keeps
its nominal schema and stays opaque. A worker uses `EffectResult::Replied`
with a nonempty receipt and the public JSON value. A request that declares
no reply still uses `Accepted`. Generate the worker interface with
`cohesive effect-types rust FILE` or `cohesive effect-types typescript FILE`.

Every record must contain exactly its declared fields. Supported leaves are
Boolean, signed 64-bit integer and text without NUL. A reply may contain up
to eight record levels including the root, 64 collection rows in total and
65,536 bytes of compact JSON excluding the receipt. Completion checks the
entire value before recording it. Replay checks the stored value again.
Replay restores ordered rows, including duplicates, from the journal.
The evaluator reads them without scheduling work or appending observations.
Revision one of the quote example checked only the count and used the quote
quantity. Revision two also checks the SKU and quantities before reserving.

#### Pure collection expressions

The `validateQuote` endpoint in [DurableReply](../lean/Examples/DurableReply.lean)
checks a multi-line quote. For quantities 2, −1, 0 and 2 the expected total
is 4. Each positive line contributes once, including duplicates.

```lean
let total := bound% (
  response.lines
  |>.filter (·.units >= 1)
  |>.map (·.units)
  |>.sum)
requireBound response.quote.approved && response.quote.quantity >= 1 &&
  expr(total) == response.quote.quantity else .declined
```

Inside `requireBound` and `forward`, write the pipeline directly. Use
`bound% (...)` for a Lean let binding and `expr(total)` to insert the
symbolic expression. To name the source, use
`let lines := collection% response.lines`. The two spellings
`lines |> map (fun x => x.units) |> sum` and `lines |>.map (·.units) |>.sum`
construct the same expression.

Filters run in order on the current row. Only matching rows reach
`.length`, `.any`, `.all`, or a `.map` followed by `.sum`, `.minimum` or
`.maximum`. The evaluator streams the rows and stops when a quantifier is
decided. It never builds an intermediate list or checkpoints a selector.
A filtered collection bound with `bound%` can also feed `atRow`.
The original function forms remain available.

| Expression | Result on an empty collection | Behavior |
|---|---|---|
| `rowsOf(r.lines)` | 0 | Count all rows |
| `atRow(r.lines, 0, sku)` | Evaluation failure | Read a scalar field at a literal zero-based index |
| `sumOf(r.lines, x => x.units)` | 0 | Sum integer projections, preserving duplicates |
| `minOf(r.lines, x => x.units)` | Evaluation failure | Minimum integer projection |
| `maxOf(r.lines, x => x.units)` | Evaluation failure | Maximum integer projection |
| `anyOf(r.lines, x => 1 <= x.units)` | False | Stop at the first true result |
| `allOf(r.lines, x => 1 <= x.units)` | True | Stop at the first false result |

Selectors can use constants and scalar expressions over the current row.
They cannot enumerate nested collections or perform effects. The linker
checks selector types before any reply arrives. An index of 64 or greater
exceeds the reply bound. A smaller index may still be outside the actual
reply. Guard indexing and extrema with a count check, as in the example.
Unselected branches stay unevaluated. Sum uses an exact wide accumulator
and requires the final value to fit a signed 64-bit integer. Arithmetic
inside a projection checks each intermediate result.

Run the recovery test on a fresh PostgreSQL 17 database with
`COHESIVE_STORAGE_TEST_URL` set as above.

```sh
export COHESIVE_STORAGE_TEST_MODEL="$(mktemp -d)/reply.cohesive"
(cd lean && lake build Examples.DurableReply && ../rust/target/debug/cohesive deployment Examples/DurableReply.lean "$COHESIVE_STORAGE_TEST_MODEL")
(cd rust && cargo test --locked --features databases --lib live_structured_reply -- --ignored)
```

## Owned invocation

[DurableChild](../lean/Examples/DurableChild.lean) shows a parent invoking one
local Work child on Unix PostgreSQL. The protocol pins the definition and
revision, the request contract and four distinct outcome names. Supply the
child's scalar fields in declaration order using expressions over inputs
and prior bindings. The linker checks both the argument types and the
exact child definition. The existing keyed child path remains available.

| Handler | Available value |
| --- | --- |
| completed | The child's declared enum or versioned record, including normal business rejection |
| failed | `terminalNode` and `diagnostic` text for the failing block and exit or execution error |
| cancelled | None |
| terminated | None |

[DurableChildRecord](../lean/Examples/DurableChildRecord.lean) declares
a `RecordResult` and selects it with `result? := some quotation` on the
child protocol. Every successful path must supply that exact contract ID,
revision and ordered layout. A child can forward an existing typed binding
or construct a result in declaration order.

```lean
completeWith quotation .ready {
  header := notice.header, lines := notice.lines, count := rowsOf(notice.lines) }
```

The exit token `.ready` stays in the private child journal. The parent
handler receives a symbolic record and can use dot notation, collection
operations and typed argument projections. Omitting `result?` preserves
the original enum protocol. A structured result is private to an owned
invocation. Public endpoints and partition joins still use enum outcomes.

Required text, integer and flag fields can be computed. Subrecords and
collections of records can be copied from typed bindings. The structured
reply codec limits nesting to eight levels, total collection rows to 64
and encoded payloads to 65,536 bytes. A projection error or oversized result
takes the failure branch. The child payload and parent observation are
stored together in one transaction. This duplicates the bounded result
so replay can compare the two copies before executing the continuation.
`live_child_records` exercises this check across two successive joins.

Use `propagate withinMs` with a budget of 1 through 86,400,000 ms. Registration
assigns one private ContinueAttempt instance to the parent slot and fixes
the absolute cutoff on the database clock. On restart the dispatcher reuses
the private input, history and cutoff. Use `partition_children(owner)` to
find the private instance for signal routing. Its wait may extend beyond
the invocation budget. The parent becomes runnable at the cutoff even if
the child is still asleep.

A child cancellation command names the owner, exact child and stable command
ID in `cancel_invoked_child`. A command accepted before cutoff wins over
expiry. Retrying the same command is safe. Otherwise a result must settle
before cutoff or the dispatcher takes the terminated branch. Settlement
and parent observation commit together under the parent lock. Parent
cancellation closes the child before parent cleanup and bypasses all four
handlers. Closure happens between activations and preserves committed
commands. The budget governs settlement, not preemption of running SQL.

The supported child is a local durable leaf with ordinary steps,
timers and signal waits. Nested ownership, remote requests, inbound reply
obligations, child finalizers, detachment and restart attempts are excluded.
The live PostgreSQL test `live_owned_invocation` covers restart on both
sides of settlement, all four branches, cancellation propagation, invalid
protocols and divergent replay.

## Partition work

[DurablePartitions](../lean/Examples/DurablePartitions.lean) uses
`Workflow.Script.forEachPartition` to reserve each line in a recorded
reply. The line ID identifies progress. The warehouse limits concurrency.
Two lines at the same warehouse are distinct work even when they reserve
the same SKU. Use `reserveLine(entry)` to pass an entire matching row or `reserveLine(entry.line)`
to pass a required nested record matching the child input.

The serial PostgreSQL profile accepts an unfiltered recorded collection,
a text progress path and an optional text capacity path. At activation,
the runtime binds all inputs from the immutable reply before starting work.
An empty collection succeeds. Blank or duplicate progress keys, undeclared
domains, excessive item counts and invalid command bindings fail the
invocation before any child starts. A business rejection takes the authored
failure continuation.

* Declare 1–64 items, positive starts and parallelism bounded by the item
  limit, at most eight active children and minimum parallelism one.
  Capacity limits apply within this group. Every selected domain must have
  a positive declared limit.
* Sort by ordinal UTF-16 progress key as in C#. Each activation starts at
  most one fresh round per group, bounded by both starts and parallelism.
  Skip saturated domains and conflicting entity keys when filling the round.
* The parent records all decisions for a round together. Replay validates
  the slots and skips recorded rounds. The single-transition profile runs
  local commands concurrently, drains the round and reuses each command's
  receipt after an interruption.

### Parent-owned children

The `reviewAll` and `reviewFast` examples use a durable child with its own
continuations. Each child waits for approval before reserving stock. The
child must declare one return case and one authored failure case. Lean
checks the complete definition including continuation bodies. The native
adapter rejects nested partition work, transaction scopes, detached
ownership, replacement attempts and finalizers on the child itself.

Install the effect policy before admission. This creates
`cohesive.partition_children`. Registration commits the entire round
before executing its first child. Each private invocation has a stable ID,
input, journal, receipt namespace and outbox. Public admission counts only
parents. Child count is bounded by the declared item limits. A deadline
more than 24 hours ahead fails registration before any child starts.

The dispatcher advances runnable children in progress order. Multiple
children can be suspended at once. The parent sleeps when every unfinished
child is waiting. A waiting child holds its slot until the round settles.
Use `partition_children(parent)` to look up live progress keys and child
IDs, then use the child's ID with `signal_registration` and `deliver_signal`.
A registration cannot deliver a signal to another child.

With `awaitAll`, an authored failure leaves siblings running. With
`failFast`, the first recorded rejection stops further starts. Closing
pending sibling registrations and recording the parent decisions share a
transaction. Engine faults fail the parent and close outstanding siblings
under either policy. Cancellation is cooperative. It prevents future
continuations and rejects late completions. It cannot revoke an external
action already taken by a worker. Committed writes and their emissions
remain durable. The parent can also receive an explicit cancellation command.

Run on a fresh PostgreSQL 17 database with `COHESIVE_STORAGE_TEST_URL` set.

```sh
export COHESIVE_STORAGE_TEST_MODEL="$(mktemp -d)/partitions.cohesive"
(cd lean && lake build Examples.DurablePartitions && ../rust/target/debug/cohesive deployment Examples/DurablePartitions.lean "$COHESIVE_STORAGE_TEST_MODEL")
(cd rust && cargo test --locked --features databases --lib live_captured_partitions -- --ignored)
# Point COHESIVE_STORAGE_TEST_URL at another fresh database before the next test.
(cd rust && cargo test --locked --features databases --lib live_owned_partitions -- --ignored)
```

## Parent cancellation

For an automatically admitted workflow on local PostgreSQL, call the
Rust host API on Unix with the public instance ID, a stable command ID
and a reason code. Both command fields must be nonblank and at most
256 bytes. Keep the same values when retrying after a lost response.

```rust
db.cancel_workflow(&instance, "cancel-42", "withdrawn").await?;
```

The committed intent changes the polling status to `Cancelling`. The
running activation can finish work before the dispatcher takes its next
turn. The cancellation command and normal completion compete on the same
parent row. An identical retry succeeds even after closure. A conflicting
command, unknown or private instance, or previously completed workflow
rejects cancellation. The API is for the trusted host. HTTP polling exposes
the status, and applications own authorization for submitting commands.

For an opted-in request the dispatcher first follows the
[request cancellation](#request-cancellation) protocol below. Otherwise,
at the next safe point the dispatcher closes outstanding child waits,
parent waits and serial leases. Already committed writes and their
emissions stand. With no finalizer the parent becomes `Cancelled` in that
transaction. With a finalizer the same transaction publishes one request
to the durable outbox. Cleanup never races a still-runnable owned child.

The [Lean example](../lean/Examples/DurablePartitions.lean) declares a
versioned external process and request contract with two mapped outcomes.

```lean
def reviewAll := reviewAllBase.onCancellation cleanup 60000
```

The timeout is mandatory, from 1 to 86,400,000 milliseconds. The budget
starts when the dispatcher publishes cleanup. Install the effect policy
before admission. The usual bounded retry policy and the same deadline
cover all deliveries. Deduplicate by the stable lease key. Cancellation
cannot revoke an action a receiver has already performed.

The worker receives the declared request contract and the cleanup process
reference as the receipt schema, with scope `cancellation`. The immutable
payload contains `input` and `cancellation`. The latter carries `attemptId`,
`processInstanceId`, `commandId` and `reasonCode`. This profile has one
attempt per instance and uses the same ID for both. It omits the optional
C# reason detail. Rust and TypeScript handler generation includes the
input and acknowledgement shapes.

Return `EffectResult::Replied` with a nonempty receipt and a value containing
only the matching string `attemptId`. This produces `Cancelled`. A refusal,
wrong attempt or expiry produces `Failed`. The database clock determines
whether a reply arrived in time, even if dispatch resumes after expiry.
A malformed response fails validation and leaves the deadline in force.
The original forward continuation never resumes after cancellation.

### Upgrading an existing automatic journal

Stop the old worker, apply [cancellation.sql](src/host/postgres/recovery/cancellation.sql)
to the journal database and verify the deployment before dispatching.
The additive migration is idempotent and preserves existing inputs, results
and histories. New installations run it automatically. Older workers cannot
interpret cancellation state and must stay stopped. The deployment pin
still governs which model can resume existing invocations.

To check cancellation, use a fresh PostgreSQL 17 database and the
`DurablePartitions` model built above.

```sh
(cd rust && cargo test --locked --features databases --lib live_parent_cancellation -- --ignored)
```

## Bounded iteration

[DurableIteration](../lean/Examples/DurableIteration.lean) reserves one unit
at a time. Its `Progress` record tracks successful writes and a decline flag.
The predicate `more p` asks whether the next unit is still needed and the
previous command did not decline.

```lean
let finalState ← iterate p := ({} : Progress) while (more p) atMost 3 else .exhausted do
  require exists stockSummary(item.sku) else .unknown
  if p.units == 1 then
    sleepUntil item.resumeAt
  let accepted ← taskPassed call takeStock(item.sku) { quantity := 1 }
  return if accepted then { p with units := p.units + 1 } else { p with declined := true }
return if finalState.declined then Result.member "short" else Result.member "reserved"
```

The initial value fixes the Lean type returned by every pass. The guard
returns a workflow flag expression over symbolic state and immutable input.
Choose a literal bound from 1 through 16 and an explicit exhaustion case.
The guard runs before the first step and after each completed body.

| Guard | Budget | Action |
| --- | --- | --- |
| False | Any | Continue after the loop with the current state, even on entry. |
| True | Positive | Run the body with one fewer pass remaining. |
| True | Zero | Return the exhaustion outcome directly. |

A request for three units can succeed on the last pass. A request for four
with sufficient inventory reserves three and returns `Exhausted`. Each
command commits independently. Use this pattern only when partial progress
is acceptable. A rejected command selects the false branch of `taskPassed`.
Storage faults interrupt execution and preserve the current attempt.

Lean specializes the remaining program for each task decision. The journal
stores the selected path through distinct operation slots and timer records.
Replay reconstructs the typed state from that path and the pinned input.
There is no separate mutable state row. State can carry symbolic fields,
constants and recorded decisions. It cannot inspect arbitrary database rows
or external payloads during authoring. Normal workflow predicate restrictions
still apply. Branching on many decisions can grow the program exponentially.
Keep the bound small and use terminal rejection edges where possible. The
64-block limit applies to the expanded graph of suspended workflows.

To run the recovery test, set `COHESIVE_STORAGE_TEST_URL` to a disposable
PostgreSQL 17 database and run from the repository root.

```sh
export COHESIVE_STORAGE_TEST_MODEL="$(mktemp -d)/iteration.cohesive"
(cd lean && lake build Examples.DurableIteration && ../rust/target/debug/cohesive deployment Examples/DurableIteration.lean "$COHESIVE_STORAGE_TEST_MODEL")
(cd rust && cargo test --locked --features databases --lib live_bounded_iteration -- --ignored)
```

## Scheduled task retries

[DurableRetries](../lean/Examples/DurableRetries.lean) gives a rejected
reservation two more opportunities to succeed as inventory changes.

```lean
require exists stockSummary(item.sku) else .unknown
retry call takeStock(item.sku) { quantity := item.quantity }
  atMost 3 retryAt [item.retryAt, item.lastAt] else .exhausted
return .reserved
```

The guard is the task result. Use `retry exists` to poll for data, or
`retry call` when every domain rejection of that command permits another
attempt. Success continues immediately. The last rejection returns the
mandatory exhaustion case. A storage failure leaves recovery at the same
attempt. External delivery has a separate lease and retry policy.

* Choose 1–16 attempts, including the immediate first try. Supply exactly
  one direct integer input field for each later attempt.
* Use absolute Unix milliseconds. PostgreSQL checks positive, nondecreasing
  deadlines within its 24-hour admission horizon before starting any work.
  Even a past deadline requires a new dispatch. A future timer parks the
  invocation without holding a connection.
* Lean expands the schedule into ordinary decisions and timers. Each
  attempt has a distinct slot. Restart replays recorded decisions, and
  command receipts cover a crash between commit and recording the result.
  Each success edge has its own copy of subsequent steps. Chaining retries
  can multiply program size. The 64-block limit applies after expansion.

Use required durability on local PostgreSQL and install the effect outbox
for timers. Run the recovery test from the repository root with
`COHESIVE_STORAGE_TEST_URL` pointing to a fresh disposable PostgreSQL 17
database.

```sh
export COHESIVE_STORAGE_TEST_MODEL="$(mktemp -d)/retries.cohesive"
(cd lean && lake build Examples.DurableRetries && ../rust/target/debug/cohesive deployment Examples/DurableRetries.lean "$COHESIVE_STORAGE_TEST_MODEL")
(cd rust && cargo test --locked --features databases --lib live_bounded_retries -- --ignored)
```

## Durable workflow branches

[DurableChildRecord](../lean/Examples/DurableChildRecord.lean) uses
`raceRecord` for Any and `forkRecords` for RequiredCount. Give two to eight
distinct names and an input projection per name. Supply one child protocol
before the result contract to reuse a definition, or name each protocol
inside the list and project its record into the common result contract.

```lean
forkRecords summary [
  "review" inspectQuote { orderId := order.orderId, dueAt := order.dueAt } as quote =>
    { total := sumOf(quote.lines, line => line.units) + 2, billable := quote.header.approved },
  "price" compute { units := order.units } as invoice =>
    { total := invoice.total, billable := invoice.billable }]
  required 2 withinMs 60000 {
    joined as selected => do
      requireBound atRow(selected.winners, 0, Result.total) ==
        atRow(selected.winners, 1, Result.total) else .declined
      return .accepted
    failed => do return .failed
  }
```

A branch projection can read the parent input, prior bindings and that
branch’s successful record. The linker checks every projection, including
potential losers. The journal retains the original winner records.
Only selected expressions run, after arbitration. A selected expression
that overflows or exceeds the record budget takes the failure edge.
Selection stays final. A different branch cannot replace that winner.

Each member gets a separate attempt and journal. Use
`partition_children` to address live members. They may wait for signals,
checkpoint, take timers and complete with a computed or forwarded record.
The parent supplies a mandatory lifetime from 1 ms through 24 hours.
A race excludes external requests, inbound obligations, nested children,
finalizers and writes so pending local registrations can close safely.

The local PostgreSQL dispatcher polls each runnable member once per turn.
Completions commit together in ordinal UTF-16 branch order within a turn.
Earlier committed turns rank first. The threshold closes outstanding waits
and records the selected results in the same transaction. Expiry or an
impossible threshold takes the failure edge. Any binds one object with
`Branch` and `Result`. RequiredCount binds `winners`, an ordered collection
of those objects, even for a count of one. Replay checks the registration,
result and order against retained children. The limit on record size and
row count applies to each result. This provides overlapping waits with
a single dispatcher. The host makes no CPU parallelism guarantee.

[DurableSettlement](../lean/Examples/DurableSettlement.lean) uses
`settleGroup` for All. Each branch starts with a cancellation-aware external
request. Its normal routes must lead directly through pure decisions to
exits. Registration and publication commit together for the complete
group. The parent succeeds if all outcomes match the declared accepted
case. A different definitive outcome selects the failure route. An
unresolved deadline fails the attempt without a business decision.

Cancellation before registration issues nothing. Until the join commits,
cancellation pins every original emission, including answered members.
Only after every forward request has resolved or expired can the dispatcher
run the members' cancellation continuations. Each uses its own typed
receipt. A restart between corrective publications resumes the remaining
members even while the first correction waits for a response. The
dispatcher drains corrective requests even if a sibling fails. Unresolved or failed cleanup fails cancellation. A later cancellation
does not revisit a committed join. Ordinary refusal does not automatically
reverse successful siblings. Model that business policy separately.

Install the updated effects schema before dispatching these plans.
Existing child rows keep null group and rank columns. The live tests
`live_child_records` and `live_request_cancellation` cover these deployments.

## Compensation scopes

Use `compensationScope` when later work depends on earlier authorizations.
The [staged payment example](../lean/Examples/DurableSettlement.lean)
uses a sequence of up to eight individual steps or parallel groups in total.
A `step` issues one request. A group issues two to eight named requests.
Each step or group pins one child protocol, its accepted exit, the reply case
carrying a committed receipt and the acknowledgement of its correction.
The correction must forward data from that member's own typed receipt.
Inputs and the optional Boolean `compensateWhen` expression use inherited
bindings and are checked before the first group starts.

Use `nested "name" [ … ] complete` to transfer a child's receipts to
its immediate parent. Use `nested "name" [ … ] compensate` to reverse
the child's remaining receipts before continuing. In the example's
`nested` endpoint the provisional bundle absorbs a completed add-on,
reverses the add-on first and releases both bundle members together.
Only a confirmed release allows the replacement charge to start.
A refusal inside a child unwinds the active chain. Cancellation during
explicit reversal finishes pending corrections and unwinds the parent.
Already released receipts stay discharged.

The compiler retains each member's ownership path and derives the end
of the innermost compensating child. This lets recovery use the existing
receipt rows without extra checkpoints for opening and closing scopes.
Child names must be unique and stable. A child must own at least one
receipt at close, including receipts inherited from completed children.
Up to four child scopes may nest beneath the root. All requests require
a correction. The plan excludes arbitrary waits and control flow between
steps. See `live_nested_compensation` for restart and ownership cases.

The dispatcher admits one step or group at a time. It waits for all replies,
retaining each original emission and decision until the parent commits
the scope observation. A definitive refusal prevents the next group
from starting. An approved receipt still needs cleanup if the child's
business check rejected its contents. After all groups succeed, a true
guard requests withdrawal. Otherwise the scope takes `completed` and
later cancellation cannot reopen it.

Cleanup proceeds newest group first. A fully committed group reverses
together and drains its siblings even if a correction fails. A partially
committed group skips denied members and reverses one at a time in
descending ordinal branch-name order. Stop on the first failed reversal
before touching older groups. An ambiguous forward timeout or unsuccessful
cleanup requires `intervention`. Successful cleanup routes to `refused`
or the guard's continuation according to its cause. Cancellation during
the scope joins any cleanup in progress and ends in Cancelled or Failed.

The registered children and outbox form the durable record. Restart reuses
their identities, and replay checks the scope plan, emission IDs and final
decision. Providers still need to deduplicate deliveries. Each correction
is a separate business request and cannot make the scope atomic. See
`live_compensation_scope` for restart, ordering and cancellation cases.

## Bounded task groups

[DurableJoins](../lean/Examples/DurableJoins.lean) checks stock in three
locations. Two successful branches suffice. Here a successful first round
avoids the third read.

```lean
parallel required 2 limit 2 cancelRemaining {
  a := { exists stockSummary(item.first) }
  b := { exists stockSummary(item.second) }
  c := { exists stockSummary(item.third) }
} else return .unavailable
return .ready
```

A workflow body can use a full rejection program after `else`. In a
`do` script, use the short form `else .unavailable`. The example also
puts a group on each side of a durable inspection request.

Choose `all`, `any` or `required N`. Each branch executes its tasks in
order and stops on the first rejection. Only a branch reaching the end
counts as a success. Every join needs a positive limit and a fallback.

| Policy | Behavior after the current round |
| --- | --- |
| `awaitRemaining` (default) | Run every eligible branch to completion or rejection, even after reaching the threshold. |
| `cancelRemaining` | Once the threshold is met, skip all remaining tasks, including unstarted branches. Read-only groups only. |
| `failFast` | Follow the rejection edge on the first failed round. Read-only `all` groups only. |

Use required durability on local PostgreSQL. The host admits up to 64
branches, a concurrency limit of 1 through 8 and 256 tasks per group.
Available connections can reduce concurrency. The declared item and
activation budgets must cover the entire group. The linker rejects
detached work, winner projections, transaction scopes, capacity domains
and mixing a catalog scan with writes. Before admission, it checks all
potential branches for conflicts on the same entity and key. Shared
reads are allowed. Each written key must belong to one branch.

The dispatcher starts one task per active branch in stable branch ID order,
drains the round and appends the ordered decisions in one conditional update.
No dependent step starts before that update commits. The pinned program
and decisions determine the next active branches and any cancellations.
A replay with a truncated or mismatched round fails closed. Unrecorded reads
may repeat. Each committed command reuses its own receipt after a crash.
A database fault never counts as a business rejection.

**A join does not roll back independent commits.** Even if the group misses
its threshold, successful writes remain committed. Use an explicit recovery
path when the business action requires compensation. Branches contain queries
and transitions. Timers, signals and external requests can separate groups
but cannot run inside them.

To reproduce the concurrency and crash tests, supply a fresh PostgreSQL 17
database through `COHESIVE_STORAGE_TEST_URL` and build the database-enabled
CLI as above. The test observes concurrent PostgreSQL lock waiters and
interrupts journal updates before reopening the deployment.

```sh
export COHESIVE_STORAGE_TEST_MODEL="$(mktemp)"
(cd lean && ../rust/target/debug/cohesive deployment Examples/DurableJoins.lean "$COHESIVE_STORAGE_TEST_MODEL")
(cd rust && cargo test --locked --features databases --lib live_durable_joins -- --ignored)
```

## Workflow channel delivery

[DurableSignals](../lean/Examples/DurableSignals.lean) connects a relay
to an approval workflow. Given a bound notice and a direct text field in
the sender input, the relay uses the process instruction

```lean
sendSignal confirmed input.destination notice
```

The receiver first suspends in a typed wait. Inspect
`db.workflow_destinations(&receiver).await?` and supply the selected
port's opaque registration as `destination`. Each port lists the clause,
contract, revision, layout and reply requirement. The address identifies
one wait. Treat it as a capability and authorize callers before sharing it.
A sender targets the registration and contract, leaving clause selection
and guards to the receiver.

* The interaction graph derives a message input on each typed wait and
  derives signal outputs from the originating bound message. It resolves
  replies against the winning request's response family. Missing producer
  information leaves a port unresolved. Use `Port.connect` to check a pair.
* The PostgreSQL adapter requires a single pinned deployment and database.
  The [channel driver](src/host/execution.rs) owns the transaction. The
  [workflow adapter](src/host/postgres/selection.rs) writes the sender's
  journal receipt and buffers the signal under its emission ID together.
  The sender resumes after commit. Recovery verifies the recorded handoff
  without delivering again. A database fault rolls back both changes.
* New sends require an open registration, matching signal role, exact
  contract revision and identical ordered record layout. A stale address,
  rejected guard, incompatible destination or full buffer fails the sender
  without committing a successful send. A committed message may still lose
  arbitration. No sender waits for the receiver's business outcome.
* The same driver publishes replies and handles direct interaction and
  legacy signal deliveries. The process journal owns wait arbitration and
  replay. Replies remain available by correlation through `request_reply`.
  This adapter does not transport signals between independent databases.

The ignored `live_workflow_channel` test uses the DurableSignals deployment
and an isolated PostgreSQL database. It injects a receiver constraint
failure, verifies rollback, restarts after retry and checks stale addresses.

## Typed outbound requests

[DurableExchange](../lean/Examples/DurableExchange.lean) shares a
`Workflow.Script.Protocol` between the caller and receiver. It declares
the versioned request, ordered payload shape and 1–16 named `ReplyCase`
values. Each response has its own contract and record shape. Supply every
handler once in any order. Use `as` to read the result in that branch.

```lean
def caller : Workflow Order Result :=
  workflow "stock/caller" 1 fun order => do
    request reserve to order.destination { quantity := order.units + 1 } withinMs 60000 {
      onOutcome accepted as confirmation => do
        requireBound confirmation.quantity == order.units + 1 else .refused
        return .reserved
      onOutcome shortage => do
        return .short
      onOutcome denied => do
        return .refused
      onTimeout => do
        return .expired
    }
```

Use `onRequest "reserve" reserve as req reply ticket priority 1 => do`
inside a bounded wait to receive this protocol. A winning handler can
issue `ticket.reply accepted req` if the request and reply shapes agree.
The linker checks every terminating path for exactly one discharge.

On Unix, install effects on the local PostgreSQL deployment and run
`dispatch_pending`. Supply an open registration from `workflow_destinations`
as the destination. The runtime checks the contract revision, payload layout
and entire response family before buffering. A stale or incompatible address
fails the send and leaves no caller receipt. A single transaction registers
the caller and buffers the request. Arbitration runs separately. A winning
receiver's reply and the caller's settlement share a second transaction.
The caller resumes on its next dispatch, including after restart.

Omit `to order.destination` for an external provider. Read the envelope with
`db.pending_request(&instance).await?`. It contains `emissionId`, `contract`,
`payload` and `dueMs`. Use the emission ID as the provider idempotency key.
This is a pull API. Reading the envelope leaves it available for recovery.
Return the response with the exact outcome and response revision.

```rust
db.settle_request(&instance, &emission, "accepted", ("stock/accepted", 1),
    serde_json::json!({"quantity": 5})).await?;
```

An exact retry succeeds. A conflicting answer or a provider attempt to
settle a local call fails. The database clock under the request lock
selects one outcome. At or after the deadline only the timeout path may
resume. A losing delivery or a missing response eventually times out.
A late local reply still discharges the receiver's obligation. Timeout
provides no evidence that the receiver stopped or rolled back work.

Payload fields use the declared order and scalar expressions over workflow
input and captured values. Response records use the existing structured
reply limits. The timeout must be 1–86,400,000 ms. Use the earlier scoped
receipt API for provider leases, retry policies and receipt publication.

## Request cancellation

[DurableSettlement](../lean/Examples/DurableSettlement.lean) models a
payment with one successful receipt and a definitive refusal. In Lean,
`settleRequest` names the result and all refusals. Both `onSettled` and
`onCancel` receive an optional symbolic receipt. `ifSettled` specializes
the continuation to the known outcome. Only the present arm can use
receipt fields. For heterogeneous outcomes use `request` with an
`onCancel` block after every `onOutcome` block. Both paths bind the same
declared response. Partial coverage is rejected.

The ordinary request API still blocks cancellation while an unprotected
request is open. Cancellation also requires all inbound reply obligations
to be discharged. Each receipt handler requires a serial ContinueAttempt
process without forks, child invocations, partitions, atomic scopes or
a cancellation finalizer. Recovery can branch, finish, abort or issue a
further bounded cancellation-aware request. Each correction follows its
own cancellation edges and must abort on timeout.

The dispatcher and cancellation command serialize on the parent row.
A normal dispatch records its routing decision before executing the
continuation. If cancellation wins first, the intent pins the outstanding
emission even if the reply has already committed. The original request
and deadline survive restart. Provider retries keep using the same
idempotency key. A successful receipt can authorize a corrective request
with its own stable emission. Refusal can skip correction. An outstanding
request sleeps until its answer or deadline and cannot block other callers.

A recovery return closes as `Cancelled`. An abort, rejected corrective
delivery or unresolved deadline closes as `Failed` with a retained
cancellation intent. A timeout never supplies a refusal or authorizes
compensation. After normal routing, a later cancellation does not revisit
earlier receipts. This profile provides serial recovery on the active
request, without an automatic stack of prior reversals. The live test
`live_request_cancellation` exercises both reply orderings, retries,
restart, bad acknowledgements and unresolved calls.

## Scoped event handlers

[DurableEventScope](../lean/Examples/DurableEventScope.lean) deploys the
[review example](../lean/Examples/Proofs/EventScope.lean). A scheduled fork and
its reciprocal event-scope join compile into one serial suspension. The
deployment profile requires the `+event-scope/1` extension exactly when the
linked application contains a scope. Each
branch owns private, acyclic continuations within the workflow's 64-block
budget. The dispatcher freezes absolute input deadlines on entry. A scoped
signal wait may omit a fallback timer because the owner can close it.

Call `workflow_destinations` to discover the active signal addresses. Pass
the returned opaque registration, exact instance, contract revision, stable
emission ID and payload to `deliver_interaction`. The registration identifies
one wait occurrence. Firing a reminder leaves sibling addresses valid. The next
wait in the same branch receives a fresh address. A stale address, disabled
guard or changed duplicate fails delivery. Within retention, an exact retry
returns its buffered, consumed or superseded disposition.

The ordinal-zero outbox row holds the frozen plan, inbox and observed rounds.
Under its lock each round advances at most one step per branch. A due interrupt
wins over body completion. Ties use ordinal branch identity and the normal
AwaitMatch rules. An interrupt cancels siblings before cleanup. Body completion
closes idle subscriptions and drains accepted handlers without rearming them.
The stored winner can therefore precede the final round. Recovery replays the
recorded times and inputs against the original plan before leaving the join.

This profile admits typed signals, timers and durable cuts. Nested forks,
inbound request obligations, child execution and arbitrary effects inside the
scope fail admission. See the [decision](../docs/decisions/scoped-event-handlers.md)
for the C# and Lean boundaries. The isolated `live_scoped_handlers` test
reopens the deployment between dispatches and verifies the journal and
terminal results for completion, interruption and parent cancellation.

## Bounded AwaitMatch

[DurableMatch](../lean/Examples/DurableMatch.lean) shows a required serial
workflow using `awaitMatch retainMs 60000 { ... }`. Give every alternative a unique
nonblank ID, a signed priority and a continuation. A signal or request names a versioned
contract and a record layout. The continuation receives a typed record.
Clauses using the same contract must agree on the record layout.

[DurableGuarded](../lean/Examples/DurableGuarded.lean) first records a matching
quote. The next wait uses the quote, original input and candidate payment.

```lean
awaitMatch retainMs 60000 {
  onRequest "pay" pay as payment reply ticket priority 1
      when payment.orderId == quote.orderId && payment.amount >= quote.amount + order.fee => do
    ticket.reply accepted payment
    return .paid
  onTimer "expiry" quote.expiresAt - 1000 priority 2 => do
    return .expired
}
```

Both `onSignal` and `onRequest` accept a Boolean `when` expression.
Use the same checked arithmetic, comparisons, conditional expressions
and bounded collection selectors as in `requireBound`. A guard sees
only its own candidate, the workflow input and prior visible results.
A reply handle becomes available inside the winning request handler.
A timer uses only the input and prior results.

At registration the interpreter computes each absolute deadline and
records just the prior scalar reads needed by each guard. Candidate reads
remain symbolic. Delivery checks every compatible guard before buffering.
A guard evaluation error rejects that emission. Short-circuiting skips
unused branches, including invalid collection projections. Replay verifies
the frozen expressions and deadlines against the original observations
and checks the winner at the recorded decision time.

* Outside an event scope, declare up to 16 alternatives including at least one absolute timer.
  Deadlines are positive Unix milliseconds. Input-only expressions are
  checked at admission, including the 24-hour horizon. A deadline that
  depends on an earlier result must be within 24 hours of registration.
  Overflow, nonpositive results or a deadline beyond that horizon fail
  the activation before the wait opens. Already due timers compete on
  the next activation. Duplicate retention is 1 to 86,400,000 ms.
* After dispatch registers a wait, obtain its address with
  `db.await_registration(&instance).await?`. Deliver up to 64 distinct
  eligible emissions per registration. Each record has the same 64 KiB,
  64 collection row and eight-level limits as a structured request reply.

```rust
let status = db.deliver_interaction(
    &instance, &registration, ("approval/confirmed", 1), "msg-42",
    serde_json::json!({"valid": true, "approved": true}),
).await?;
```

A successful first delivery returns `buffered`. Keep polling `dispatch_pending`.
The dispatcher locks the registration, reads the database clock and considers
all buffered deliveries and every timer due at that instant. Highest priority
wins, then smallest clause ID, then smallest emission ID in ordinal UTF-16
order. A due timer competes even if the signal arrived earlier. Give a hard
cutoff higher priority than all signals. Once settled, the registration closes.

The journal stores the frozen registration, eligible inputs, decision time,
clause ID and optional winning emission ID. Replay checks the decision before
binding the payload. An exact retry during retention returns `buffered`,
`consumed` or `superseded`. Missing registrations, false guards on every
matching clause, conflicting duplicates, full buffers and new arrivals after
closure are rejected. Retention limits retries and does not delete history.
The simple signal API below keeps
its own registration and deadline rules.

## Inbound requests and replies

[DurableInbound](../lean/Examples/DurableInbound.lean) declares two
`ReplyCase` values with versioned contracts, terminal outcomes and record
shapes. Each winning request creates one obligation. A timeout or losing
request creates none. An eligible delivery is still only buffered until
arbitration commits.

```lean
def process : Workflow Input Result :=
  workflow "approval/window" 3 fun input => do
    awaitMatch retainMs 60000 {
      onRequest "check" confirmed as notice : Notice reply ticket [accepted, refused]
          priority 5 when input.eligible => do
        ifBound notice.approved then do
          ticket.reply accepted notice
          return .approved
        else do
          ticket.reply refused notice
          abort .expired
      onTimer "close" input.dueAt priority 6 => do
        return .expired
    }
```

Declare 1 to 16 response cases per request. A reply uses one complete
bound record of the selected shape, including nested records and collections.
The handle is scoped to the winning continuation. Each path must consume it
once before a return or failure. The Lean linker and Rust admission check
both branches. Independent requests can have simultaneous obligations.
A live obligation cannot cross a fork, partition dispatch, recurrence or
outbound call. Cancellation is rejected until all winning requests have
a durable response. Infrastructure faults never synthesize a business reply.

```rust
db.deliver_interaction(
    &instance, &registration, ("approval/check", 1), "request-42",
    serde_json::json!({"approved": true}),
).await?;
// The dispatcher continues independently. Read again after it advances.
let response = db.request_reply(&instance, &registration, "request-42").await?;
```

The local PostgreSQL adapter stores the envelope as a completed workflow
journal step. It includes the request contract, request emission, registration,
reply contract, outcome and payload. The row identity supplies the stable
reply emission ID. Replay reconstructs the response and checks it against
the journal before advancing. Retrying the read returns the same envelope.
A pending, losing or unknown request returns `None`. Use the delivery
disposition to distinguish a superseded request. The API is pull-based
and does not publish to an external transport.

## Timers and guarded signals

[DurableWaits](../lean/Examples/DurableWaits.lean) opens an approval window
at an absolute time and accepts one correlated confirmation. The deadline
and the optional guard are direct fields of the immutable workflow input.

```lean
sleepUntil input.opensAt
await confirmed when input.eligible until input.dueAt retainMs 60000 else fail .expired
return .approved
```

* Supply positive Unix timestamps in milliseconds. At first admission the
  host checks all branches. No deadline may exceed PostgreSQL time plus
  24 hours or precede a timer earlier on that path. An overdue timer becomes
  eligible on the next dispatch. Replaying an admission keeps its original times.
* Each signal needs a deadline, a failure exit and a retention interval of
  1 through 86,400,000 ms. A false guard disables delivery while preserving
  the timeout. Omitting `when` leaves the correlation and deadline checks
  in force. A timeout follows the authored failure edge and the caller sees
  `WorkflowStatus::Failed`.
* Initialize the deployment and run `install_effects` as above, including
  when upgrading an existing queue. Keep calling `dispatch_pending` after
  idle periods. Each poll wakes up to 64 due waits. Timers and signals
  never consume worker leases, attempts or reconciliation slots.
* A timer can fire at its deadline. A signal remains eligible throughout
  the deadline millisecond. Its timeout can win starting the next millisecond.
  The database records one observation under a row lock. Restart checks the
  registered wait, the guard and the task history before following the edge.

A trusted adapter can look up the current registration and pass its opaque
identifier to an authorized sender. The adapter must authenticate senders.
The notice has no payload. Keep the original registration and delivery ID
on retries, including retries after completion.

```rust
if let Some(wait) = db.signal_registration(&instance).await? {
    db.deliver_signal(
        &instance, &wait.registration, ("approval/confirmed", 1), "notice-42",
    ).await?;
}
```

A different instance, registration, contract revision or competing delivery
cannot complete the wait. An identical delivery reuses success through the
retention interval measured from acceptance. A delivery ID is unique within
the instance. Retention bounds the replay response window. Journal rows
remain available for recovery. Early signals are rejected without buffering.

Run the live test with a fresh disposable PostgreSQL 17 database supplied via
`COHESIVE_STORAGE_TEST_URL` and the same database-enabled binary as above.

```sh
export COHESIVE_STORAGE_TEST_MODEL="$(mktemp)"
(cd lean && ../rust/target/debug/cohesive deployment Examples/DurableWaits.lean "$COHESIVE_STORAGE_TEST_MODEL")
(cd rust && cargo test --locked --features databases --lib live_serial_waits -- --ignored)
```

## Recovery across independent authorities

[DurableMixed](../lean/Examples/DurableMixed.lean) keeps the
[Mixed](../lean/Examples/Mixed.lean) inventory placement and opts into
a separate realization. Rebuild the deployment and initialize a fresh pair
of stores. There is no upgrade from a host-local queue or a partially
seeded installation.

```lean
def durableMixed := realize durableService { mixedInfra with
  id := "fulfillment/durable-mixed"
  processes := .postgresWithReceipts database
  admission := { capacity := 1000 } }
```

1. PostgreSQL owns admission, the original polling URL, serial history and
   terminal result. Setup binds the deployment and a fresh installation UUID
   to both stores. A different inventory installation fails verification
   even when it serves the same model. Never clone or restore stores independently.
2. Before dispatch, PostgreSQL claims each workflow command by instance and
   step in `cohesive.command_intents`. It compares root, key, operation and
   payload on retry. The pinned model, resource assignments and partition
   selectors determine the exact route. A claim alone says nothing about success.
3. The owning store checks the receipt for that occurrence and intent. A
   conditional inventory write publishes the decision and row together.
   Losing its reply leaves the step pending. Recovery can adopt the receipt
   or retry a missing write under the same ETag protocol. Rejection also
   produces a receipt. Compensation is a separate occurrence with the same rules.
4. The dispatcher checkpoints the observation and eventually publishes the
   result. A stopped host can be replaced without another client submission.
   Other observers can see intermediate state. There is no cross-store
   transaction or consistent snapshot.

The [C# replay host](../src/Cohesive.Storage/Processes/ProcessOperationReplayHost.cs)
and [Cosmos receipt decision](../docs/decisions/cosmos-process-transition-receipts.md)
motivate the receipt boundary. The [PostgreSQL recovery fence](../src/adapters/Cohesive.Adapters.Postgres/PostgresProcessRecoveryProfile.cs)
cannot fence a remote writer. Run **one active dispatcher**, restarting only
after its predecessor has stopped. This qualifies process crashes. It does
not cover a partitioned live worker, failover between regions or store loss.

Assume trusted stores and gateway, durable acknowledged writes, atomic
conditional replacement, current point reads after reconnect and retention
of admissions, intents, observations and receipts for the full retry lifetime.
There is no pruning. Recovery requires eventual availability and enough room
for receipts in each bounded item. An unavailable or full partition can
stall the serial queue until repaired. Use the host-local profile only when
the application explicitly accepts admission loss.

## Run and verify

From the repository root with the [fulfillment prerequisites](examples/fulfillment/README.md)
and a local copy of the evaluator, run

```sh
bash rust/package.sh
python3 -B rust/examples/fulfillment/check.py --storage --evals ../cohesive-evals
```

Omit `--evals` for the local crash suite. To run manually, use
`rust/target/release/cohesive-runtime` and
`rust/target/durablefulfillment.cohesive` in the [service instructions](examples/fulfillment/README.md#run-the-service).
Initialize a dedicated fresh database once. The serving role also needs
permission to lock the deployment row with `SELECT FOR UPDATE` and to use the
invocation identity sequence. Restart with the same database and artifact
using `serve`. Poll the previously returned URL before submitting again.
The storage pin covers the application, authority, journal format and retained
capacity. Inspection checks the required journal columns. There is no migration
from the local queue, which has no durable record of the public IDs.

## Relational flows

Inspect the [common delivery and recovery plans](../lean/design/Interactions.md#executing-a-computation-on-an-admitted-channel)
with `lake env lean --run Examples/Receivers.lean --execution` from `lean/`.
The [driver](src/host/execution.rs) publishes the command decision or workflow
admission only if the same transaction records a receipt and dequeues the
occurrence. An exact replay verifies the retained receipt and only dequeues.
A trigger that suppresses either required write causes rollback, even if the
database reports no SQL error. Repeated failures leave the occurrence pending.

The [Lean example](../lean/Examples/Receivers.lean) connects a stock reservation
to a demand command and depletion to a private replenishment workflow.
Build it with `bash rust/package.sh` or use `cohesive deployment Examples/Receivers.lean receivers.cohesive`
from `lean/`. Supply a fresh PostgreSQL 17 database through
`COHESIVE_RESOURCE_primary`. For the packaged build, run from the repository root.

```sh
cat > seed.json <<'JSON'
{"orders":[{"id":"a","status":"Draft"}],"reservations":[],
 "inventory":[{"sku":"widget","available":10}],"planning":[{"sku":"widget"}]}
JSON
COHESIVE_SETUP=1 rust/target/release/cohesive-runtime seed rust/target/receivers.cohesive seed.json
COHESIVE_ADDR=127.0.0.1:8080 rust/target/release/cohesive-runtime serve rust/target/receivers.cohesive
```

Submit a request from another shell and read the planning view after delivery.

```sh
curl -H 'Content-Type: application/json' -d '{"requestId":"one","orderId":"a","sku":"widget","quantity":10}' http://127.0.0.1:8080/fulfillment
curl http://127.0.0.1:8080/planning/widget
```

The 202 response acknowledges fulfillment admission. The original workflow
can finish before either subscriber. Eventually `requested` becomes true.
If replenishment wins the race, `recordDemand` refuses the sample and the
receipt records that outcome. Each event follows its own originating command
commit. Later workflow compensation does not retract an earlier publication.

### Keyed computation checkpoints

The [keyed scan](../lean/design/Interactions.md#accumulate-state-by-key)
uses the existing subscriber lock. Each subscription has its own state even
when multiple subscribers share the same operator. Processing follows actual
serialized delivery order. The retained channel promises neither producer
commit order nor event-time order. Use an order-insensitive computation if
the application requires an invariant across possible delivery orders.

For a fresh occurrence the worker reads one row of `cohesive.flow_cells`,
using the subscriber and a fixed-size hash of the input key. The checkpoint
also carries the original key, which must match exactly on restore. A missing
row selects the seed. The table retains one latest checkpoint per distinct
subscriber and key. Protect it as authoritative data and restore it with
the corresponding receipts. A foreign key prevents deleting a cell while
its receipts remain, even for filtered outcomes. Startup checks the
constraint. Receipt replay alone cannot reconstruct state. Unwindowed cells have no automatic
eviction. Repair and state migration require operator intervention.

The candidate state, command decision or workflow admission, receipt and
dequeue commit together. Filtering, invalid destination input and domain
refusal are conclusive outcomes and advance the cell. A malformed source or
checkpoint, overflow, missing target, exhausted admission capacity or storage
failure leaves the delivery pending. A persistent error blocks that subscriber
until repaired. An exact retry with a receipt skips evaluation entirely.

The deployment pin includes the initial state, layout, update, selection
and channel evidence. A changed definition requires a new store or an explicit
migration. Existing stateless `postgres-serial/15` deployments retain their
original profile and pins. The live [recovery test](src/host/postgres/flow_tests.rs)
exercises two subscribers, concurrent workers, a fault after the target write,
reconnection, replay, bad state and unlogged storage.

### Advance an event-time watermark

[Windowed scans](../lean/design/Interactions.md#window-a-scan-by-event-time)
add the interval start to each cell identity. Progress begins at zero and
survives restart even when every cell has expired. A trusted source owner
may advance one subscriber with `PostgresApplication::advance_watermark`
or the database-enabled host. For the [test deployment](../lean/Tests/WindowFlow.lean)
the first minute closes at the following advance.

```sh
cohesive-runtime watermark DEPLOYMENT restock/minutes 65000
```

Use the same resource configuration as the serving deployment. Establish
a safe lower bound across **all** contributing partitions and in-flight
producers first. The host rejects a new advance while paused or while
deliveries are queued. An empty queue alone cannot establish completeness.
A premature advance is irreversible and can classify valid data as late.
With no progress assertions, open state can grow without bound.

The worker and the advance share a subscriber lock. One transaction
detaches receipt references for closed cells, deletes those cells and
persists progress. The cutoff is inclusive at start + width + grace.
If the receipt and checkpoint disagree on the interval start, the
reference stays attached and blocks deletion. Any failure rolls back all
three changes. Retry the same value after a
lost acknowledgement. An equal request returns zero evictions. A smaller
value fails. Large advances hold the lock for the entire retirement, so
prefer regular increments to infrequent sweeps.

The receipt retains the input, window start, observed watermark and
original outcome. Exact retries skip classification and evaluation.
A distinct late occurrence records a terminal `late` outcome and dequeues
without touching state or the destination. Eviction bounds the lifetime
of accumulator cells only. Receipts have no pruning policy here.

### Execution policy and channel evidence

Re-export deployments for `postgres-serial/15`. Flow pins now include the
[portable computation](../lean/design/Interactions.md#run-a-computation-without-a-channel)
with its exact input and output layouts. Earlier stores are incompatible.
Preserve existing receipts and checkpoints for an explicit migration or
start a fresh store with a deliberate replay boundary. There is no automatic
migration. Each flow still needs its own binding and settlement evidence.

The [planning worker](../lean/Examples/Receivers.lean) yields after 16 busy
polls, sleeps 50 ms on an empty poll and retries after 25, 50, 100, 200, 400,
800 and then 1000 ms while failures continue. A successful poll resets retry
state. The replenishment worker uses the defaults below.

| Field | Default | Constraint |
|---|---:|---|
| `batchSize` | 64 | 1–1024 busy polls before yielding, also the maximum inherited outbox page |
| `idleMs` | 100 | 1–60000 ms after an empty poll |
| `retryMs` | 100 | Positive initial retry delay at most `maxRetryMs` |
| `maxRetryMs` | 100 | At most 60000 ms, equal to `retryMs` for fixed delay |

Each occurrence still has its own transaction. Delays apply per worker
after releasing the subscriber lock. Another host can retry sooner. These
settings provide no distributed rate limit or elapsed-time guarantee.
Rebuild and restart to retune them. A changed deployment digest can reopen
the same pending deliveries when only the worker settings changed.

The [binding check](src/host/postgres/flows.rs) reconstructs the expected
channel variant from the compiled Lean catalog and the admitted process
engine. Only a journal-backed variant supplies the workflow admission
receipt. See the [composition rules](../lean/design/Interactions.md#what-exactly-happens-once)
for the proof assumptions and exact scope of each guarantee.

### Settlement and recovery

* Deployment admission requires durable receipts, one synchronous coordinator
  with Read Committed isolation, unordered at-least-once delivery and no timed
  replay demand. A workflow requires the PostgreSQL journal. Acyclic chains
  are allowed. The compiler rejects feedback until explicit progress rules exist.
* The existing [capture path](src/host/postgres/changes.rs) writes publications
  and pending deliveries with the originating receipt. For row changes a
  trigger captures the committed update. For an inherited log the reader
  commits its seen positions with pending work, then drains that page before
  reading more. The externally owned log must preserve immutable IDs and
  images for the deployment partition.
* One subscriber lock protects the next delivery. Each receipt uses the
  pinned subscriber and stream occurrence ID. Emissions additionally check
  the originating instance, step, ordinal, producer and payload against
  the command receipt. A retry compares the original row and capture time,
  including fields omitted from the result. Distinct equal payloads retain
  distinct IDs. The local profile uses the same PostgreSQL statement capture
  tick in microseconds for both temporal coordinates. It provides no business
  time or commit ordering. Historical lookups remain in Lean. Event-time scans use an
  explicit payload field independent of these capture ticks.
* A filtered row or invalid destination input records a terminal observation
  without executing the target. A command reuses the ordinary mutation,
  concurrency control, receipt and outbox in the subscriber transaction.
  Domain refusal is conclusive. A workflow commits its durable admission in
  that transaction. The private `flow:<subscriber>` dispatch binding and request
  identity are disjoint from public admission. The normal serial dispatcher
  runs even if no workflow HTTP endpoints exist.
* Inspect `cohesive.stream_pending` for unsettled deliveries. Inspect
  `cohesive.stream_receipts.flow_result` for the decision or workflow instance,
  then read `cohesive.invocations` for completion. Invalid source evidence,
  a missing target, database failure or exhausted admission capacity leaves
  the delivery pending. A persistent failure blocks this subscriber until
  repaired. There is no dead-letter policy, automatic pruning or migration
  of a changed flow pin. Public and private workflows share the retained
  capacity. Size it for the installation lifetime.

The [C# delivery contract](../src/Cohesive.Tests/ExecutionKernel/ChannelDeliveryGuaranteeTests.cs)
separates protocol delivery from application atomicity. The
[capability suite](../src/Cohesive.Tests/ExecutionKernel/ChannelCapabilityConformanceTests.cs)
requires evidence from one coherent configuration. The
[atomic cut tests](../src/Cohesive.Tests/ExecutionKernel/ChannelAtomicAndRequestReplyCutConformanceTests.cs)
motivate the rollback checks here. The C# PostgreSQL runner can schedule
multiple subjects concurrently. This worker serializes each subscriber.

The [C# subscription](../src/adapters/Cohesive.Adapters.Postgres/PostgresCommandSubscriptions.cs)
allows a crash between delivery and checkpoint. The [reaction target](../src/Cohesive.Storage/Processes/MachineReactionTarget.cs)
resolves uncertain writes by exact receipt under fresh authorization.
The [Cosmos tests](../src/Cohesive.Tests/Cosmos/CosmosDomainEventInboxTests.cs)
check that a reused identity cannot change its content. This Rust profile
closes the local settlement gap with one transaction. It assumes a trusted
single-partition host and its database role. Cross-authority receipt resolution,
per-subject ordering, per-call authorization and bounded recovery budgets
require additional capabilities.

The [live tests](src/host/postgres/flow_tests.rs) exercise rollback, two
workers, replay after lost acknowledgement, altered evidence and both change
feed modes. The [service harness](examples/fulfillment/check.py) also kills
the generic host while a receipt constraint blocks settlement, repairs the
constraint and restarts from the same pinned store.

## What a restart does

1. [Admission](src/host/postgres/recovery.rs) locks the singleton deployment row.
   A second statement under Read Committed sees the previous admitter's commit.
   HTTP stores the binding as `http:<admission name>` under the exact deployment pin.
   Polling checks this binding and the instance together. An exact method
   and input match wins before the capacity check. Reusing the
   request key with different intent yields 409. A new request at capacity
   yields 503. The public operation ID is also the workflow occurrence ID.
   Only a committed admission earns a 202. Retry an uncertain acknowledgment
   with the same request ID and input.
2. The [worker](src/host/postgres/admission.rs) checks for pending work on startup
   and after completion. A wakeup reduces latency. A one-second idle poll
   covers lost notifications. One active host runs one dispatcher and drains
   pending invocations in admission order, giving cancellation requests priority.
   Concurrent admissions are supported.
3. [Request.walk](src/plan/application/process.rs) owns predicates, branching
   and compensation. At each task it gives the executor the compiled slot
   and a lazy operation. The journal checks the next saved slot and returns
   its branch result without polling the operation. Pure predicates are
   recomputed from the pinned input. A new result must be appended before
   following its edge. Each append and terminal update compare the expected
   history length. A mismatched slot or trailing history stops execution.
4. Outside a block, a crash can separate an entity commit from the journal append. The atomic
   receipt at `(instance, slot)` lets a retry recover the original decision
   and event list. For example, if stock reached zero before the crash,
   re-evaluating the reserve guard would incorrectly reject the order.
   Replaying the receipt preserves the successful reservation. Compensation
   calls the ordinary release transition with its own stable occurrence.
   An unrecorded read may run again because no dependent operation has begun.
5. The final write both finishes the workflow and publishes its public result.
   A business rejection completes normally. A typed scope abort also
   completes with its declared result. An unscoped failure exit retains
   a failed status and releases the worker. A definitive error preparing a
   command from pinned inputs also terminates the invocation. It consumes no
   observation slot. The same conditional completion write retains the failure
   without exposing diagnostics to the client. Earlier effects remain committed.
   A crash before this write may retry the task. Database inspection failures
   return 503 on polling. Storage and journal errors leave pending work for retry after
   250 ms. A persistent error can block subsequent orders. There is no
   automatic dead-letter policy.

The [crash tests](examples/fulfillment/recovery.py) interrupt journal writes
using a rollback trigger and a sequence marker in disposable databases.
After observing the marker they kill the host, remove the fault and restart.
They cover admission before the first branch is persisted, committed reserve,
submit, record and compensation, and interruption just before completion.
A previously missing order becomes present during downtime to detect an
incorrect repeat read. Six orders also compete for six units by requesting two each,
with concurrent duplicates and a second restart at capacity.
[Adapter tests](src/host/postgres/recovery_tests.rs) discard an admission
reply, check divergent history, retain a terminal failure and reject schema
drift. These are development checks. The independent evaluator's barrier,
failure injection and mutation qualification remain separate work.

## Atomic blocks and sagas

For deployments with lexical blocks the journal pins `serial-scopes/1`.
Programs without blocks keep `serial-observations/1`. The
[Lean observation](../lean/Cohesive/Portable/JournalWire.lean) retains
ordinary task entries. A block entry identifies the block slot, whether
it committed and the ordered task slots and decisions within it.

For a PostgreSQL block the [transaction interpreter](src/host/postgres/atomic.rs)
creates a savepoint before the first task. Success commits effects, receipts and
the journal entry together. On a domain abort, rollback to the savepoint
discards all provisional writes. The outer transaction records the negative
decision before a handler or correction can run. A failed append leaves
neither effects nor an observation for that block. When the commit response
is lost, a fresh dispatcher reads the committed history first.

Replay checks the block, task order, decision count and exit against the
pinned program without repeating observed I/O. It trusts stored branch
values. Structural checks cannot authenticate a rewritten history.
The [workflow interpreter](src/plan/application/process.rs) reconstructs
the correction stack from successful forward commits, including when a
restart occurs midway through compensation. The original refusal survives
a later change to the subject. See [structured compensation](../lean/design/Transactions.md#structured-compensation)
for the intervention rule.

The [live tests](src/host/postgres/saga_tests.rs) force journal publication
failures, reopen pools, interrupt a worker blocked on a row lock, exercise
an ordinary rollback handler and reject inconsistent block entries.
All profiles require one active dispatcher. They supply no cross-store
transaction or external service recovery.

### Independent saga participants

[MixedSaga](../lean/Examples/MixedSaga.lean) places both inventory commands
on the independent Cosmos authority. [Admission](src/host/postgres/deployment.rs)
checks every potential participant against the linked operations, including
catalog scans and rollback branches. A remote block must be a single
transition with direct commit and abort edges. See the
[placement table](../lean/design/Transactions.md#independent-blocks).

The worker holds no PostgreSQL transaction while waiting on Cosmos. It uses
the same [command protocol](#recovery-across-independent-authorities) for
the forward and corrective transitions. The durable address is the invocation
and **task** slot. The journal uses the **block** slot to group observations.
A correction has its own task slot, stable across restarts.

| Last durable evidence | Recovery |
| --- | --- |
| Coordinator intent only | Look up the receipt on the pinned item. If absent, attempt the original conditional write. A conflict requires another receipt lookup. |
| Item decision with matching intent | Adopt the decision, including a refusal, and append the block observation in PostgreSQL. A failed append repeats reconciliation. |
| Unavailable authority, missing subject or conflicting receipt | Leave the instance pending. Never advance, return stock or report completion on this evidence. |
| Recorded block | Replay the saved branch and reconstruct the outstanding corrections without invoking this task again. |

These boundaries follow the C# [lost reversal reply tests](../src/Cohesive.Tests/ExecutionKernel/FulfillmentRecoveryTests.cs)
and [operation replay host](../src/Cohesive.Storage/Processes/ProcessOperationReplayHost.cs).
The C# Cosmos adapter uses a partition-local transactional batch. The Rust
adapter keeps state and receipts in the same bounded item. It requires
pre-seeded membership and trusted receipt contents. There is no distributed
worker fence or automatic reconciliation after loss of stored evidence.

Run the [HTTP crash suite](examples/mixed_saga.py) from the repository root
with Docker, PostgreSQL 17 Alpine and the database binaries available.

```sh
python3 -B rust/examples/mixed_saga.py --bin rust/target/debug
python3 -B rust/examples/mixed_saga.py --bin rust/target/debug --emulator
```

CI uses a single conditional item test double. The second command uses the
[pinned Cosmos emulator](examples/REALIZATION.md) and its loopback gateway.
Both kill the host before and after remote publication, inject a conflicting
correction receipt, interrupt a journal append, and verify the original
polling identity, final state and exact occurrences.

## Reconciliation with C# and the Unix journal

| Existing mechanism | Decision carried forward |
|---|---|
| [C# requirement collector](../src/Cohesive.Processes/Compilation/ProcessInterpreterRequirements.cs) and [conformance tests](../src/Cohesive.Tests/ExecutionKernel/ProcessInterpreterRealizationTests.cs) | Separate application demand, attempt policy and target. Keep explicit requirements when the deployment permits loss. This first lifetime guarantee covers admission through polling. C# also inventories lifecycle control and worker evolution. |
| [C# recovery requirements](../src/Cohesive.Processes/Compilation/ProcessRecoveryRequirements.cs) and [Durable Task planner](../src/adapters/Cohesive.Adapters.DurableTask/DurableTaskProcessRealizationPlanning.cs) | Check the exact declared workflows against the executor. A dispatcher does not establish effect fencing. The Rust adapter qualifies single-host crash recovery only. |
| [C# durable runtime](../src/Cohesive.Storage/Processes/ProcessDurableRuntime.cs) | Keep one interpreter and continue from retained observations at safe points. The finite subset consumes just a Boolean for each task. |
| [C# Durable Task admission](../src/adapters/Cohesive.Adapters.DurableTask/DurableTaskProcessStartAdmission.cs) | Retain the first intent and its scheduling identity. A single PostgreSQL row is both the admission and the discoverable work item here. |
| [C# PostgreSQL store](../src/adapters/Cohesive.Adapters.Postgres/PostgresProcessDurableStore.cs) and [worker fence](../src/adapters/Cohesive.Adapters.Postgres/PostgresProcessWorkerFence.cs) | Separate logical identity from worker ownership. This prototype requires a single active worker. Multi-host takeover would require validating a worker epoch in every effect commit. |
| [Unix journal](src/host/runtime/durable.rs) | Pin the program and retain the observation that determines continuation. Both interpreters use the compiled workflow and [Lean journal contracts](../lean/Cohesive/Portable/JournalWire.lean). The file journal also persists query rows, child positions, waits and checkpoints. Its state and effects publish together by file replacement. |
| [PostgreSQL receipts](src/host/storage.rs) | Keep entity and receipt publication atomic. Unscoped tasks append progress separately before advancing. A block publishes progress with its transaction. |

The Unix format stays intact. A serial slot alone cannot address a repeated
query row or a child wait. Supporting those on PostgreSQL requires
parent capture, batch, position and continuation identity plus typed row and
wait observations. There is no implicit fallback. The serial profile trusts
database integrity and dedicated writers. It retains all identities and
updates a JSONB array per unscoped task, fork round or block. Admission scans the bounded invocation set.
This favors short G0 workflows. Multiple active workers, arbitrary external
effects, database loss, journal migration and automatic pruning are out of scope.

## Terminal task failures

The [C# Durable Task interpreter](../src/adapters/Cohesive.Adapters.DurableTask/DurableTaskSequentialProcessInterpreter.cs)
has a scheduler that can report a failed execution. Here the serial worker
owns that classification. It distinguishes a definitive failure before
command I/O from a domain refusal and a deferred attempt. A SQL error,
lost publication reply or inconsistent journal never selects a domain
branch or marks the instance failed. A persistent deferred error can still
block the queue. The evaluator tests the pre-effect path separately from
authored failure exits.

## Restate as a second target

This is a design for a separate adapter. No Restate server or SDK ships in
this prototype. The [Rust workflow API](https://docs.rs/restate-sdk/latest/restate_sdk/#workflows)
provides a keyed run handler and shared handlers. Its
[journaled actions](https://docs.rs/restate-sdk/latest/restate_sdk/context/trait.ContextSideEffects.html)
inspired the lazy observation boundary. A previously recorded value can
satisfy the step without executing its I/O again.

| Cohesive requirement | Proposed Restate realization | Remaining evidence |
|---|---|---|
| Stable admission | Keep the bounded request ledger. Submit a workflow keyed by deployment authority and operation ID. Retry a lost dispatch with that same key. | Kill after admission and after dispatch before acknowledgment. Check conflicting input and retained capacity. |
| Deterministic walk | Reuse the compiled workflow. Implement the task boundary with one named `ctx.run` per task, returning the versioned serial observation. Validate its slot on replay. | Pin handler version and program digest. Test the changed-read counterexample. |
| Atomic business effect | Call the existing PostgreSQL command adapter inside the action using the original occurrence. Keep its receipt. | Kill after the database commit before the action result reaches the journal. Verify one debit, one event and one compensation where applicable. |
| Terminal status | Map business rejection, terminal error and retryable inspection failure separately. Reconcile completed results back to the public ledger. | Prove completion remains retrievable across the public retry horizon and a second restart. |

The SDK forbids nested context operations inside a journaled action. Keep
workflow calls, timers and signals at the handler level. A Restate journal
entry cannot atomically commit an external PostgreSQL transaction. The
receipt closes that gap. A workflow key identifies one invocation and
does not serialize unrelated orders sharing an SKU. Preserve the existing
entity concurrency obligation independently. Match
[completion, journal and idempotency retention](https://docs.rs/restate-sdk/latest/restate_sdk/configuration/index.html)
to the campaign before enabling this target. Run the same crash matrix
against both targets and measure admission, recovery time and retry work.

## Run a durable conversation

Build with `cargo build --manifest-path rust/Cargo.toml --release --locked --features databases`
at the repository root. Each command below opens the same SQLite journal in a
fresh process. The file must already exist. Run from the repository root.

```sh
cd lean
export PATH="$PWD/../rust/target/release:$PATH"
export COHESIVE_RESOURCE_tenders="$(mktemp)"
artifact="$(mktemp -d)/tender.cohesive"
cohesive protocol Examples/TenderService.lean "$artifact"
cohesive-runtime protocol "$artifact" explain
cohesive-runtime protocol "$artifact" start t1 10
cohesive-runtime protocol "$artifact" view t1 freight/broker
cohesive-runtime protocol "$artifact" send t1 freight/broker <<'JSON'
{"ticket":{"protocol":{"id":"freight/tender","revision":1},"instanceId":"t1","position":0},"input":{"message":{"id":"quote","sender":{"id":"freight/broker","revision":1},"flow":{"id":"tender/offer","revision":1},"payload":{"cents":20000}}},"timeMs":20}
JSON
cohesive-runtime protocol "$artifact" view t1 freight/carrier
cohesive-runtime protocol "$artifact" status t1
```

For PostgreSQL, add `postgres` after the artifact path on the compile
command and set `COHESIVE_RESOURCE_tenders` to the connection URL. Use
one store for the life of the instance. Changing the resource mapping
can point clients to an empty database. The protocol ID and instance ID
address a journal within that database. The exact deployment hash pins
the revision, projections and binding. A different deployment cannot
silently adopt that journal. Retain the original artifact for recovery.

Use the ticket from the current participant view. Here the carrier can
counter or decline at position 1 through time 86400020 inclusive. Only
the scheduler should issue the following command, once the deadline has
arrived. The runtime never advances time on its own.

```sh
cohesive-runtime protocol "$artifact" timeout t1 <<'JSON'
{"ticket":{"protocol":{"id":"freight/tender","revision":1},"instanceId":"t1","position":1},"input":"timeout","timeMs":86400020}
JSON
cohesive-runtime protocol "$artifact" status t1
```

At the deadline the first valid commit wins. An incompatible input for
the same ticket then fails as stale. After an uncertain commit, repeat
the original start time or the exact ticket and input, including message
ID. A retry returns the current view without republishing, even after
later decisions. A changed message under a reused ID conflicts. The
sender must retry failed deliveries and the receiver must poll its view.

`ProtocolRuntime` is a trusted host interface. Authenticate and authorize
the role and instance outside this interface. Supply trusted observation
times in milliseconds, scope IDs uniquely per instance and restrict
`start`, `explain`, `status` and `timeout` to operators. The CLI lets the
operator play all roles. A view omits uninvolved messages and global
outcomes, though timestamps, ticket positions and enabled actions can
reveal progress. Explicit exchanges must convey any business result a
participant needs to learn.

Each accepted input publishes the whole journal under an exclusive writer.
Readers replay the full history to derive mailboxes and deadlines. Use this
profile for short histories with potentially long waits. There is no
compaction or background scheduler. A committed offer delivers to the
journal mailbox. External effects, notification, authentication and
business settlement require separate integrations. See the
[projection contract](../lean/design/Protocols.md#participant-projection)
and [cross-process test](examples/protocol.py).

## Deploy the tender roles

`bash rust/package.sh` builds the following files under `rust/target`.
Use `cohesive-runtime` from the release directory on each host. To rebuild a
single role from `lean/`, run
`cohesive participant Examples/TenderCarrier.lean tender-broker.cohesive broker`.
Keep the original role files for existing instances. Adding the broker and
manager mailboxes changes the sample's previous carrier-only deployment pin.

| Host | Artifact | Local resource environment variable | Channel environment variable |
| --- | --- | --- | --- |
| Coordinator | `tendercarrier-protocol.cohesive` | `COHESIVE_RESOURCE_tenders` | Owns the listener |
| Broker | `tender-broker.cohesive` | `COHESIVE_RESOURCE_broker` | `COHESIVE_CHANNEL_offers` |
| Carrier | `tender-carrier.cohesive` and `tendercarrier.cohesive` | `COHESIVE_RESOURCE_carrier` | `COHESIVE_CHANNEL_bids` |
| Pricing manager | `tender-manager.cohesive` | `COHESIVE_RESOURCE_pricing` | `COHESIVE_CHANNEL_approvals` |

On the coordinator, configure a PostgreSQL URL and independent high-entropy
secrets in `COHESIVE_PROTOCOL_TOKEN_B`, `COHESIVE_PROTOCOL_TOKEN_C` and
`COHESIVE_PROTOCOL_TOKEN_M`. Each grant names one existing instance, role
and credential alias. A repeated secret fails listener startup.

```sh
cohesive-runtime protocol tendercarrier-protocol.cohesive start demo 10
cohesive-runtime protocol tendercarrier-protocol.cohesive serve 8791 \
  demo freight/broker B demo freight/carrier C demo freight/pricing-manager M
```

Give each participant just its own secret as `COHESIVE_PROTOCOL_TOKEN`.
For a single-machine test set the role's channel variable to `127.0.0.1:8791`.
The adapter accepts only numeric loopback socket addresses and posts to
`/exchange`. For separate machines use trusted local sidecars that authenticate
the remote connection, encrypt the external leg and protect the listener.
The built-in client sends the bearer credential to the configured local
endpoint. It never follows redirects. Neither authentication nor storage
credentials belong in the portable model.

Use separate persistent SQLite files for broker and manager. Create the
empty files once. The broker obtains a ticket, stages a typed offer and
synchronizes it. The deployment command `explain` requires no secrets.

```sh
cohesive-runtime participant tender-broker.cohesive explain
cohesive-runtime participant tender-broker.cohesive sync demo
cohesive-runtime participant tender-broker.cohesive stage demo <<'JSON'
{"ticket":{"protocol":{"id":"freight/tender","revision":1},"instanceId":"demo","position":0},"input":{"message":{"id":"quote","sender":{"id":"freight/broker","revision":1},"flow":{"id":"tender/offer","revision":1},"payload":{"cents":20000}}}}
JSON
cohesive-runtime participant tender-broker.cohesive sync demo
```

On the carrier use a separate PostgreSQL database. Enroll the bid once,
then pass the application to every sync. The local inbox, offer and process
admission commit together. Drive admitted workflows separately.

```sh
printf '%s\n' '{"bids":[{"id":"demo"}]}' > bids.json
COHESIVE_SETUP=1 cohesive-runtime seed tendercarrier.cohesive bids.json
cohesive-runtime install-effects tendercarrier.cohesive <<'JSON'
{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}
JSON
cohesive-runtime participant tender-carrier.cohesive sync demo tendercarrier.cohesive
cohesive-runtime dispatch-pending tendercarrier.cohesive
cohesive-runtime participant tender-carrier.cohesive inbox demo
cohesive-runtime participant tender-carrier.cohesive sync demo tendercarrier.cohesive
cohesive-runtime dispatch-pending tendercarrier.cohesive
```

The first dispatch stages the 21,000-cent counteroffer in the mailbox.
Sync sends it to the coordinator. The second dispatch replays the receipt
and records the local workflow result. The last two commands can run in
either order. `install-effects` takes a fixed workflow effect policy on
standard input. Run it after database setup and before the first admission.
The policy installs the workflow journal. Participant sync owns transport
retries independently. The updated carrier deployment needs a new
installation or an explicit migration from the old program pin.

For continuous operation replace `sync demo` with `follow demo 1000`.
The process makes one attempt at a time, sleeps for the specified positive
number of milliseconds after each successful turn and prints changes in
position or rejection. A supervisor owns restart and backoff on failure.
Stop it explicitly when the conversation is over. Empty role permissions
can also mean a private step or an indefinite human wait.
Use `inbox demo` to inspect the complete local record and `stage demo` to
queue the next intent. On a lost reply, restart with the same store and
identity. Never allocate a new message ID to retry an uncertain outcome.

Run `python3 -B rust/examples/external_channels.py` from the repository
root after packaging for the counteroffer and approval sequence and the
[multi-turn negotiation](../lean/design/Protocols.md#negotiate-across-multiple-turns).
The latter uses `tenderrounds-protocol.cohesive`, `tenderrounds.cohesive`
and the three `rounds-<role>.cohesive` participant artifacts on fresh stores.
Run `install-effects` before processing the first offer. The workflow journal
reserves one open turn per mailbox. Run both participant sync and workflow
dispatch. A send awaiting a reply has no worker lease or local deadline.
Check the carrier inbox for a pending request, then the coordinator ticket
and deadline. The broker must echo the request's exact `replyTo` as
`inReplyTo` on the revision. Retry a lost sync unchanged. After expiry,
submit the coordinator timeout and sync again to wake the fallback path.
A settled turn can survive a dispatcher crash without another network call.
The [channel design](../lean/design/Protocols.md#external-participant-channels)
describes which identifiers survive host and adapter changes.

## Run a participant over HTTP

The [tender service](../lean/Examples/TenderService.lean) has a
`participants` profile. One PostgreSQL database decides the conversation.
The broker and pricing manager use local SQLite files and the carrier uses
another PostgreSQL database. Give each process only its own resource.
All hosts load the same artifact. Changing a role binding changes its pin.
Keep the original deployment and resource mapping for existing instances.

For a local demonstration, use the release tools above from `lean/`.
Set `COHESIVE_RESOURCE_tenders` to a development PostgreSQL URL on the
authority. Give the listener and its authorized broker client the same
fresh `COHESIVE_PROTOCOL_TOKEN`. Use a different token per role and
instance. In the authority shell run the following commands.

```sh
cohesive protocol Examples/TenderService.lean /tmp/roles.cohesive participants
cohesive-runtime protocol /tmp/roles.cohesive start demo 10
cohesive-runtime protocol /tmp/roles.cohesive listen demo freight/broker 8791
```

The listener exposes one loopback endpoint for this instance and role.
It stamps requests with Unix milliseconds at arrival. Use the same clock
domain for timeouts. This development adapter assumes a trusted machine.
For deployment, authenticate both sides, bind the principal to an authorized
instance and role, and route authenticated replies to `ProtocolRuntime::confirm`.
The artifact pin and receipt checks alone do not establish sender identity.

In a separate broker shell, poll once to obtain the offer ticket. Stage
the offer locally, then poll again to send it and install the receipt.
The broker shell needs only the artifact, client token and SQLite file.

```sh
set -o pipefail
export COHESIVE_RESOURCE_broker="$(mktemp)"
sync_broker() {
  cohesive-runtime protocol /tmp/roles.cohesive request demo freight/broker |
    curl --silent --show-error --fail http://127.0.0.1:8791/exchange \
      -H "Authorization: Bearer $COHESIVE_PROTOCOL_TOKEN" \
      -H 'Content-Type: application/json' --data-binary @- |
    cohesive-runtime protocol /tmp/roles.cohesive confirm demo freight/broker
}
sync_broker
cohesive-runtime protocol /tmp/roles.cohesive stage demo freight/broker <<'JSON'
{"ticket":{"protocol":{"id":"freight/tender","revision":1},"instanceId":"demo","position":0},"input":{"message":{"id":"quote","sender":{"id":"freight/broker","revision":1},"flow":{"id":"tender/offer","revision":1},"payload":{"cents":20000}}}}
JSON
sync_broker
cohesive-runtime protocol /tmp/roles.cohesive inbox demo freight/broker
```

Keep the SQLite path on restart. To recover after an interrupted exchange,
repeat `sync_broker` with that same file. The top-level `pending` field holds
unresolved work. `latest.request.pending` is evidence of a past submission.
Inspect `latest.rejection` for a stale choice or occurrence conflict before
assuming success. A locally queued input may still lose to an explicit
timeout. Only the coordinator records that decision. An adapter with its
own clock and transport can pipe the same request through
`cohesive-runtime protocol FILE exchange ID ROLE MS` on the authority.

The exchange uses compact JSON. The local host bounds a poll including
its pending send to less than 2 MiB. Before committing a decision the
authority verifies each configured role's projected view fits below
4 MiB, leaving room for the echoed request and metadata in an 8 MiB
reply. Oversized progress fails closed. A conversation that reaches the
projection limit can require operator intervention. Use this profile for
short histories. Polling, retries and timeouts need an external driver.
Standalone confirmation settles delivery to the role mailbox. An
application-owned role must use the local transaction described below.

## Commit an offer and schedule review

[TenderCarrier](../lean/Examples/TenderCarrier.lean) uses two separate
PostgreSQL 17 databases. Set `TENDERS_URL` and `CARRIER_URL` to fresh
writable databases with synchronous commits. From `lean/`, with the
release binaries on PATH, build both deployments from the same source.
Only the application process needs the carrier database.

```sh
cohesive protocol Examples/TenderCarrier.lean /tmp/carrier-protocol.cohesive protocol
cohesive deployment Examples/TenderCarrier.lean /tmp/carrier.cohesive
printf '%s\n' '{"bids":[{"id":"t1"}]}' > /tmp/bids.json
COHESIVE_RESOURCE_carrier="$CARRIER_URL" COHESIVE_SETUP=1 \
  cohesive-runtime seed /tmp/carrier.cohesive /tmp/bids.json

coordinator() {
  COHESIVE_RESOURCE_tenders="$TENDERS_URL" \
    cohesive-runtime protocol /tmp/carrier-protocol.cohesive "$@"
}
carrier() {
  COHESIVE_RESOURCE_carrier="$CARRIER_URL" cohesive-runtime "$@"
}
carrier install-effects /tmp/carrier.cohesive <<'JSON'
{"maxAttempts":1,"initialDelayMs":1,"maxDelayMs":1,"retryable":[]}
JSON
coordinator start t1 10
coordinator send t1 freight/broker <<'JSON'
{"input":{"message":{"flow":{"id":"tender/offer","revision":1},"id":"quote","payload":{"cents":20000},"sender":{"id":"freight/broker","revision":1}}},"ticket":{"instanceId":"t1","position":0,"protocol":{"id":"freight/tender","revision":1}},"timeMs":20}
JSON

carrier protocol /tmp/carrier-protocol.cohesive request t1 freight/carrier |
  coordinator exchange t1 freight/carrier 30 |
  carrier receive /tmp/carrier.cohesive t1
carrier dispatch-pending /tmp/carrier.cohesive
carrier protocol /tmp/carrier-protocol.cohesive inbox t1 freight/carrier
carrier protocol /tmp/carrier-protocol.cohesive request t1 freight/carrier |
  coordinator exchange t1 freight/carrier 40 |
  carrier receive /tmp/carrier.cohesive t1
carrier dispatch-pending /tmp/carrier.cohesive
```

The pipe stands in for authenticated transport. A host must authorize
the instance and authenticate the coordinator before calling
`PostgresApplication::confirm_participant`. The receiver commits the new
inbox prefix, the bid's price and command receipt, and a review invocation.
Its first `settlements` group contains the decision and workflow ID.
A single active worker can call `dispatch-pending` repeatedly to execute
admitted work. It prints `false` when there is no pending work. Review
sets `reviewing` later and does not alter the original settlement. The
[workflow response](../lean/design/Protocols.md#respond-from-the-admitted-workflow)
and its journal receipt share the next commit. A late offer acknowledgement
cannot clear that pending response.

If a local write fails, retry the same reply. After an ambiguous commit,
inspect the mailbox or resubmit the reply before staging a new intent.
Failed admission leaves the whole new prefix unconfirmed. Admission
capacity limits the lifetime number of retained requests. Finishing a
workflow does not free a slot. See [the reaction contract](../lean/design/Protocols.md#transactional-participant-reactions)
and [the live rollback tests](examples/participant_application.py).

## Deliver a protocol signal to an existing wait

[StockReview](../lean/Examples/StockReview.lean) runs on the Unix PostgreSQL
workflow host with a separate SQLite conversation authority. The
[example test](src/host/postgres/participant/tests.rs) uses these steps.

1. Load the application deployment, initialize storage and call
   `install_effects` with an explicit retry policy before admission.
2. Use `admit_workflow` to start `review` or `receipt`. Run `dispatch_pending`
   until the workflow registers its wait. Select the authored addressing mode.
   * For a direct response, call `db.workflow_reply_addresses(&instance).await?`.
     Select the address by `contract()` and serialize it as `replyTo` on the
     outgoing message. The manager echoes the projected address as
     `inReplyTo`. Retain the same request envelope on retry. The host
     derives addresses from the open wait. The adapter owns outbound delivery.
   * For an independent notification, send the declared business key.
     PostgreSQL matches immutable input with a bound JSONB containment
     predicate, checks the stored operation and current contract, and
     requires one registration. This can scan and lock multiple candidates
     in the bounded admission table. No secondary index is provisioned here.
   * For an explicit address, use `workflow_destinations` for a typed signal
     or `signal_registration` for a notice. Supply the workflow ID and
     registration in the declared fields.
3. Obtain a new address for every suspension. Deliver
   the authenticated coordinator reply with `confirm_participant`. Check
   the local settlement for the workflow ID, registration, stable emission
   and disposition. A rejection rolls back the local transaction. Replaying
   a committed reply uses the original receipt.
4. Continue driving `dispatch_pending`. A buffered signal competes with
   other candidates until the next activation. Read `workflow_status`
   for the eventual result. Process restarts do not require redelivery.

The unpublished pair encoding of `resume` has become a tagged selector.
Rebuild affected deployments. A changed participant pin requires explicit
storage migration or fresh test storage. Ordinary protocol messages without
routing metadata retain their original encoding.

Only local inbox progress and wait admission share a transaction. The
conversation can finish while the workflow is still waiting for its worker.
See the [binding rules](../lean/design/Protocols.md#resume-a-registered-workflow).
Run `python3 -B rust/examples/participant_application.py` from the repository
root after packaging. It uses disposable PostgreSQL databases and a
temporary SQLite file.
