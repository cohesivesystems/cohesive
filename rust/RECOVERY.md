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
interpreter admits only finite serial workflows. No extra scheduler service
or new dependency is required.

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
   pending invocations in admission order. Concurrent admissions are supported.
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
loop iteration or a child wait. Supporting those on PostgreSQL requires
parent capture, batch, position and continuation identity plus typed row and
wait observations. There is no implicit fallback. The serial profile trusts
database integrity and dedicated writers. It retains all identities and
updates a JSONB array per unscoped task or block. Admission scans the bounded invocation set.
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
coordinator start t1 10
coordinator send t1 freight/broker <<'JSON'
{"input":{"message":{"flow":{"id":"tender/offer","revision":1},"id":"quote","payload":{"cents":20000},"sender":{"id":"freight/broker","revision":1}}},"ticket":{"instanceId":"t1","position":0,"protocol":{"id":"freight/tender","revision":1}},"timeMs":20}
JSON

carrier protocol /tmp/carrier-protocol.cohesive request t1 freight/carrier |
  coordinator exchange t1 freight/carrier 30 |
  carrier receive /tmp/carrier.cohesive t1
carrier dispatch-pending /tmp/carrier.cohesive
carrier protocol /tmp/carrier-protocol.cohesive inbox t1 freight/carrier
```

The pipe stands in for authenticated transport. A host must authorize
the instance and authenticate the coordinator before calling
`PostgresApplication::confirm_participant`. The receiver commits the new
inbox prefix, the bid's price and command receipt, and a review invocation.
Its first `settlements` group contains the decision and workflow ID.
A single active worker can call `dispatch-pending` repeatedly to execute
admitted work. It prints `false` when there is no pending work. Review
sets `reviewing` later and does not alter the original settlement.

If a local write fails, retry the same reply. After an ambiguous commit,
inspect the mailbox or resubmit the reply before staging a new intent.
Failed admission leaves the whole new prefix unconfirmed. Admission
capacity limits the lifetime number of retained requests. Finishing a
workflow does not free a slot. See [the reaction contract](../lean/design/Protocols.md#transactional-participant-reactions)
and [the live rollback tests](examples/participant_application.py).
