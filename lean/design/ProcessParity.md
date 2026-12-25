# Process semantic parity

This companion to the [platform matrix](../PARITY.md) compares the
[C# canonical nodes](../../src/Cohesive.Processes/IR/ProcessNodes.cs) and
[reference interpreter](../../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.cs)
with [Lean workflow bodies](../Cohesive/Portable/Application.lean),
[effects](../Cohesive/Portable/Process.lean) and the
[Rust workflow compiler](../../rust/src/plan/application/process.rs).
The C# reference handles all 19 nodes below, including the cancellation
finalizer as lifecycle metadata. Support in an individual C# adapter can vary.

Lean authors can use raw effects with labeled continuations for every
effect row. “Edges” means structural validation and serialization only.
“Schedule” refers to the [specialized shipping table](../Cohesive/Portable/Schedule.lean).
Lean's ordinary body interpreters require an adapter at any effect.
PostgreSQL means the local required-durability dispatcher on Unix.
The Unix process journal requires redelivery. A related structured operation
does not imply execution of its general effect form.

| C# node | Lean authoring and IR | Lean reference | Rust execution | Recovery and evidence |
|---|---|---|---|---|
| InvokeTransition | call, perform or raw effect | Body task | Structured commands | PostgreSQL occurrence receipts, recovery_tests |
| EvaluateRelation | exists, fetch or raw effect | Body query | Point and catalog tasks, captured rows by profile | Serial decisions, keyed journal snapshots, DurablePacking |
| Choice | require or choice | Typed predicate | Pure predicate | Replay from input, Benchmark |
| Match | matchText | Text cases | Text equality | Replay from input, Store |
| Return | return, done | Result | Exit | Persisted outcome, recovery_tests |
| Fail | abort, fail | Failure | Failure exit | Serial failure, saga_tests |
| Request | request, requestRecord, settleRequest | Schedule for receipt-only calls | Scoped two-case calls and projected requests with typed terminal branches | live_serial_effects, live_structured_reply, live_typed_exchange, live_request_cancellation |
| EmitEvent | emit, emitEvent | Schedule | Bound receipt publication | Outbox and shipping journal, live_serial_effects |
| SendSignal | sendSignal | Typed message ports | Serial handoff to an open local signal registration | PostgreSQL live_workflow_channel |
| AwaitMatch | await, awaitMatch | awaitWinner, resumeWait, schedule | Bounded typed signals, requests and expression timers in serial workflows, simple child waits | PostgreSQL live_guarded_await, live_await_match, live_serial_waits and ChildWait |
| Timer | sleepUntil, timer | resumeWait | Direct input deadline | PostgreSQL timer and child waits, live_serial_waits |
| Reply | onRequest, ticket.reply, replyWith | Path validation | One typed terminal reply per winning request in a serial workflow | PostgreSQL live_inbound_requests |
| DurableCut | checkpoint, durableCut | Child wait | Child checkpoint | Child journal, ChildWait |
| Fork | parallel, raceRecord, forkRecords, settleGroup | Scheduled or named owned branches | Structured tasks, shipping and bounded private workflows | PostgreSQL rounds, live_durable_joins, live_child_records |
| Join | all, any, required or scheduled join | JoinMode and typed winner projections | PostgreSQL record races, quorums and receipt barriers | live_durable_joins, live_child_records, live_request_cancellation |
| InvokeProcess | require child, invokeProcess | Typed child inputs and four exhaustive handlers | Keyed child workflow and PostgreSQL owned serial invocation | DurablePacking, DurableChild, DurableChildRecord, live_owned_invocation, live_child_records |
| ForEachPartition | Keyed loops and typed reply collections | Captured rows | Unix keyed batches and PostgreSQL child rounds | DurablePacking, DurablePartitions |
| RepeatAcrossActivation | iterate acrossActivations, raw effect | Recurrence.decide | Native serial scalar recurrence | live_native_recurrence, separate live_bounded_iteration for expansion |
| CancellationFinalizer | Workflow.onCancellation, Workflow.finalizer | Schedule | PostgreSQL bounded request and shipping cleanup | live_parent_cancellation, schedule cancellation and reconciliation tests |

## Composed operations

| Composition | Lean authoring | Lean reference | Rust execution | Recovery and evidence |
|---|---|---|---|---|
| [Scoped event handlers](../../docs/decisions/scoped-event-handlers.md) | Script.eventScope over scheduled branches | EventScope.start, advance, receipt and cancel | [PostgreSQL scope journal](../../rust/RECOVERY.md#scoped-event-handlers) | Examples.Proofs.EventScope, ScopedEventHandlerTests and live_scoped_handlers |
| Compensation scope | compensationScope, compensateWhen | Checked receipt groups and guarded exits | Nested ownership, individual steps and bounded group reversal | PostgreSQL live_compensation_scope, live_nested_compensation |

## Evidence and remaining gaps

[Parity.py](../Tests/Parity.py) checks this table against the C# node declarations
and checks the live test inventory against the Rust recovery suite. Run with
`--postgres` after packaging to replay the dedicated fixtures. The separate
[fulfillment harness](../../rust/examples/fulfillment/check.py) owns
`live_durable_admission`. The dispatcher also exercises bounded retries
(`live_bounded_retries`) and captured rows (`live_captured_partitions`).

* [Review](../Examples/Proofs/EventScope.lean) exercises a deadline, withdrawal,
  two reminders and concurrent indexing. The Lean reference accepts child
  terminal observations and records cancellation requests for propagated
  children. PostgreSQL supports finite scopes of directed typed waits, direct
  deadlines and cuts. A handler can rearm at another wait. Child invocations
  inside a scope are rejected at deployment. Ordinary serial children remain
  available before and after it.
* [TenderRounds](../Examples/TenderRounds.lean) spends a protocol ticket and
  waits for an addressed observation. [DurableExchange](../Examples/DurableExchange.lean)
  targets a registered workflow or provider with an explicit reply family.
  Both use the serial effect journal. A participant observation cannot take
  over a request obligation. The [external channel test](../../rust/examples/external_channels.py)
  covers restart, delayed and duplicate replies, expiry and local rollback.
  [ParticipantReplies](../Tests/ParticipantReplies.lean) checks that a protocol
  send requires a discharged reply ticket. These interactions compose existing nodes.

* [DurableSignals](../Examples/DurableSignals.lean) checks the sender and
  receiver with `Port.connect`. [DurableInbound](../Examples/DurableInbound.lean)
  checks request and reply ports. The shared channel driver commits local
  handoffs. A successful send means the destination buffered the message.
  The receiving process arbitrates the winner separately. Local requests
  also match the complete response family. Compare `live_workflow_channel`
  against C# signal identity and stale-attempt cases, and `live_typed_exchange`
  against C# request admission and settlement crash cases. The
  [platform matrix](../PARITY.md) links the suites. General workflow handoffs
  across independent stores remain open. Protocol participants have a separate
  HTTP path with explicit peer routing.

* [DurableExchange](../Examples/DurableExchange.lean) follows the C# request
  model for evaluated payloads, exact terminal identities and branch-local
  outputs. The bounded profile uses a distinct wire variant for the explicit
  timeout and optional registration, preserving installed receipt calls.
  Payloads project scalar expressions. Replies can be nested records.
  A local response and caller settlement commit together. External providers
  use the same settlement checks with a stable emission ID.
* [DurableSettlement](../Examples/DurableSettlement.lean) follows the
  [C# cancellation rules](../../src/Cohesive.Processes/INTERNALS.md) for
  exhaustive cancellation edges and exact-attempt settlement. Lean specializes
  the optional typed receipt to presence or absence on each serial edge.
  Only an admitted result can supply the receipt. A timeout cannot supply
  absence. The [PostgreSQL profile](../../rust/RECOVERY.md#request-cancellation)
  fails cancellation on an unresolved deadline. Ordinary calls without
  cancellation routes still block cancellation while open. The grouped
  form starts every request atomically and holds every cancellation edge
  until all original requests have settled or reached their deadline.
* The same example's `staged` endpoint retains committed receipts across
  [bounded compensation groups](../../rust/RECOVERY.md#compensation-scopes).
  Like the [C# parallel compensation tests](../../src/Cohesive.Tests/ExecutionKernel/ParallelCompensationTests.cs),
  it reverses complete groups together and partial groups one receipt at a
  time, newest group first. Refusal and cancellation trigger cleanup.
  A typed `compensateWhen` guard can request it after successful work.
  The `nested` endpoint follows the [C# scope builder](../../src/Cohesive.Processes/Authoring/CompensationGraph.cs).
  Individual steps and parallel groups share the same ordered receipts.
  Child completion transfers ownership. Explicit child compensation consumes
  only that suffix before the parent continues. Both require owned receipts.
  Mixed protocols within a group, shared nullable join bindings and a
  distinct public CancellationFailed status remain open.

* [DurableChildRecord](../Examples/DurableChildRecord.lean) uses the
  [PostgreSQL fork profile](../../rust/RECOVERY.md#durable-workflow-branches).
  Any yields a single Branch and Result record. RequiredCount yields an
  ordered collection of those records. A projected fork pins each member’s
  workflow, arguments and successful record type. The parent evaluates
  one expression per selected branch against its own result and the
  inherited bindings. [C# join validation](../../src/Cohesive.Processes/IR/ProcessDefinitionValidator.cs)
  also permits contracts outside the concrete record profile. Nullable
  projections, arbitrary inline branch graphs and selectable arbitration
  policies remain open.

* [DurableMatch](../Examples/DurableMatch.lean) checks priority and both
  identifier tie-breakers. The [PostgreSQL profile](../../rust/RECOVERY.md#bounded-awaitmatch)
  rejects stale and late deliveries, reuses exact duplicates and retains
  the winning clause and emission.
* [DurableGuarded](../Examples/DurableGuarded.lean) follows the
  [C# interpreter](../../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.cs)
  for evaluating timers on the entering token and guards on the candidate
  token. The serial PostgreSQL adapter uses positive absolute Unix
  milliseconds in place of C# instants. It checks eligibility before buffering
  and again at arbitration and replay. Only a winning request creates a debt.
  Pre-registration buffering, alternative disposition policies and the full
  C# expression type system remain outside this profile.

* [DurableInbound](../Examples/DurableInbound.lean) checks the winning
  request branch, typed responses and missing or repeated discharge.
  C# checks producer identity, visibility, contract ownership and fork
  restrictions. This serial profile additionally requires discharge on
  every authored exit, including failure. It rejects cancellation while
  a request is owed a reply. The [local reply API](../../rust/RECOVERY.md#inbound-requests-and-replies)
  exposes the persisted envelope by registration and request emission.
* [Lean proof fixtures](../Examples/Proofs/Workflow.lean) and
  [codec vectors](../Tests/ProcessCodecs.lean) cover shapes. They do not
  establish behavioral equivalence. [Child waits](../Tests/ChildWait.lean)
  and [packing](../Tests/DurablePacking.py) exercise narrower profiles.
* [PostgreSQL tests](../../rust/src/host/postgres/recovery_tests.rs) and
  [saga tests](../../rust/src/host/postgres/saga_tests.rs) cover restart,
  receipt reuse and fault injection. The [recovery guide](../../rust/RECOVERY.md)
  separates local transactions and compensations from suspended programs.
* [C# recurrence tests](../../src/Cohesive.Tests/ExecutionKernel/ProcessHigherOrderReferenceInterpreterTests.cs)
  establish initial state entry, polling, exhaustion, stalled progress and
  recovery. The recurrence policy counts repeat transfers. A carried state
  initializes by entering the body once before the first check. The Lean
  pre-test loop can skip that body. Its arbitrary Lean state transformations
  extend beyond the portable scalar expression language.
* The [native profile](../../rust/RECOVERY.md#native-recurrence) adds
  one reusable body, four decisions and a checkpoint per repeat. The
  baseline could only decode the generic effect. The previous Lean bounds
  excluded zero unchanged observations and allowed values at or above
  the repeat budget. Lean and Rust now follow the
  [C# validator](../../src/Cohesive.Processes/IR/ProcessDefinitionValidator.cs).
* [Continuation bindings](../../rust/RECOVERY.md#captured-values) carry
  selected point columns and command decisions on the producing edge.
  The Rust serial interpreter checks scalar command arguments and recurrence
  inputs in the same environment. Accepted request receipts keep their
  nominal contracts. `live_continuation_bindings` and `live_typed_results`
  cover source changes during suspension and interruption after commit.
* [Structured results](../../rust/RECOVERY.md#structured-results-and-expressions)
  follow the [C# interpreter](../../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.cs)
  for contract-checked outputs and expression evaluation against the current
  token. Rust keeps single assignment within a serial path. The native profile
  admits flat point projections and transition decisions. Guards and command
  arguments use the shared scalar evaluator. `live_structured_results` checks
  both waits, rejection, overflow, corrupt replay and recovery after commit.
* [Structured request replies](../../rust/RECOVERY.md#structured-request-replies)
  validate the complete value before binding it on the accepted edge.
  The request contract pins required nested records and bounded collections.
  Guards and command arguments can inspect the recorded rows.
  The settlement receipt remains opaque. `live_structured_reply` exercises
  refusal, corrupt replay and recovery after commit. Propagation of outstanding obligations
  through joins remains open.
* [Partition work](../../rust/RECOVERY.md#partition-work) follows the
  [C# process interpreter](../../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.cs)
  for unique ordinal progress identities, per-domain capacity, bounded starts
  and both failure modes. The native PostgreSQL profile supports local
  commands and parent-owned serial children with independent journals.
  `live_owned_partitions` covers signal routing, restart, fail-fast closure
  and late delivery. The dispatcher uses bounded rounds. Detachment,
  nested partition work and per-child cancellation finalizers remain open.
* [Parent cancellation](../../rust/RECOVERY.md#parent-cancellation) follows the
  [C# interpreter](../../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.cs)
  for command identity, closing owned children before cleanup and requiring
  an acknowledgement for the exact attempt. The Unix PostgreSQL profile
  supports one external request with a mandatory deadline. It uses the
  retained instance ID as the sole attempt ID. Optional JSON reason detail,
  replacement attempts and child detachment remain outside this profile.
* [Pure collection expressions](../../rust/RECOVERY.md#pure-collection-expressions)
  follow the [C# evaluator](../../src/Cohesive/Execution/PortableExpressionReferenceEvaluator.cs)
  for array order, zero-based selection, empty quantifiers and short-circuiting.
  The native subset projects scalar fields at literal indices and fuses
  single-row selectors with quantifiers and integer reductions. Lean
  pipelines and the original function forms lower to the same operations.
  An optional row predicate adds streaming filtering in Lean and Rust.
  The C# Process expression profile has no corresponding Where operator.
  C# uses
  decimal sums and averages. Rust currently requires an integer sum and
  has no average. Empty extrema fail when evaluated because workflow scalars
  cannot carry C# undefined. Standalone collection construction, general
  Select, Contains and sequence edits remain open.
* [Recurrence expressions](../../rust/RECOVERY.md#recurrence-expressions)
  use the same evaluator for initialization, next state, guard and progress.
  As in the C# interpreter, next state and guard read the old bindings.
  Completion and exhaustion skip progress evaluation. The native test
  `live_policy_expressions` checks typed admission, overflow, checkpoint
  values and restart after a committed command.
* [Owned invocation](../../rust/RECOVERY.md#owned-invocation) follows the
  [C# invocation protocol](../../src/Cohesive.Processes/INTERNALS.md) for
  exact ContinueAttempt identity, explicit terminal mapping and result
  availability. A private child can return a closed enum or an exact
  versioned record. The record profile supports required scalar fields,
  nested records and collections of records within the reply budgets.
  The child retains an internal exit case. Only the record crosses the
  successful join. The failure projection retains a terminal block and
  one diagnostic. Optional fields, a diagnostic collection, remote
  reconciliation, child finalizers and detachment remain open.
  Compare identical traces before claiming parity. Migration of in-flight
  instances across definition changes needs a separate compatibility policy.
