---
kind: decision
status: accepted
authority: cohesive.processes.owned-children
owners: [cohesive-core]
applies_to: [cohesive-processes, cohesive-storage, cohesive-adapters-durable-task]
last_verified: 2026-12-13
supersedes: []
---

# Wait for owned child Processes before acknowledging withdrawal

A carrier application requires three checks with at most two active. If the customer
withdraws while those checks run, the third must stay queued and never start. A check
that already finished keeps its outcome. A worker may disappear between any two steps.

## Choose exact child composition

Use one parent Process per independently cancellable group. Its continuation already
owns the admission bound, child registrations, request identities and result edges.
An embedded lexical scope would need rules for capturing local values, suspending the
enclosing token and transferring ownership across exits. None of those capabilities
is needed here. Keep the existing IR and [finalizer contract](authored-process-cancellation-finalization.md).

- `ForEachPartition` with `AwaitAll` routes to the completed or failed edge after all
  checks settle. The example fails the parent on the failed edge. A child refusal by
  itself does not request cancellation.
- `Propagate` issues one stable cancellation intent per active child. `Detach` releases
  that obligation. Pending children become `CancelledBeforeStart`.
- `OnCancellation` makes the parent wait for all propagated closures and then run
  one exact finalizer. A child owning grandchildren must itself declare that same
  waiting policy to provide a transitive guarantee. A child without a finalizer can
  close before its own descendants. A scope name or an instance-id prefix grants no ownership.
- An identical closure is idempotent. Another attempt, a sibling's evidence or a
  conflicting terminal kind cannot discharge the obligation. A completion that raced
  cancellation counts as closure and cannot reopen the successful business path.

## Read the evidence

| Observation | What the caller can conclude |
| --- | --- |
| `ChildCancellationRequested` and a projected intent | Cancellation was requested for that exact child. |
| `WaitingForPropagatedChildren` | The parent is still cancelling. Inspect the remaining intents. |
| `ChildCancellationSettled` and `CancellationClosure.Outcome` | The child reached a particular terminal outcome, possibly completion. |
| `CancellationFinalizerStarted` | All required closures arrived. The parent still needs the matching acknowledgement. |
| `CancellationFinalizerResolved` | Inspect the phase. `Acknowledged` permits `Cancelled`. A failed or wrong-attempt acknowledgement yields `CancellationFailed`. |
| An unresolved operation without an acknowledgement | The operation ledger retains uncertainty. Reconcile against its original identity before inferring closure. |

A child can close while a payment provider still owes evidence. Inspect that child's
operation ledger and provider receipts separately. To require provider settlement
before closure, author that obligation in the child. Closure alone guarantees neither
a refund nor a reversal.

## Adapter boundaries and qualification

The [reference interpreter](../../src/Cohesive.Processes/Execution/ProcessReferenceInterpreter.cs)
owns child state and the finalizer gate. The native driver derives closure from the
retained terminal acknowledgement before consuming other replies. Reopen the store
and reuse the start receipt. The native driver advances one operation per cycle,
so two outstanding checks do not imply two simultaneous network calls.

Register the native adapter with a compiled parent and exact child plans. The old
contract-only constructor is removed. A parent can use multiple adapters, one per
declared request. Durable Task binds against the worker catalog. Both runtimes
prepare the result mapping at registration and reject incompatible schemas before work
starts. A materialization protocol declaring the child result type for all four outcomes
retains that representation. Typed invocations use the child result on success,
`ProcessChildFailure` on failure and the terminal kind on cancellation or termination.

The terminal node is portable. Diagnostics are intentionally optional evidence.
Durable Task includes the diagnostics retained in its orchestration result. Native
activation receipts retain the terminal trace without the diagnostic list, so their
failure payload contains an empty list. Branch on the terminal outcome or node when
the decision must be portable. Put domain reasons in an explicit business result.

The native driver settles every ready closure in one activation, in intent order.
The cycle bound still applies to new dispatches and reconciliation attempts. A bounded
return with work pending requires resumption from the same start receipt.

[OwnedChildScopeTests](../../src/Cohesive.Tests/ExecutionKernel/OwnedChildScopeTests.cs)
covers the reference round trip and native worker replacement with in-memory,
SQLite and PostgreSQL stores. A queued child reply becomes late on cancellation.
Redelivering it after either terminal outcome cannot append another activation.
For each commit, match the Explain trace reference to the normalized trace, then
inspect its events in commit order. While a child needs reconciliation, the
operation ledger identifies the unresolved request. An absent closure alone
cannot distinguish that case from an ordinary wait.

The Durable Task emulator tests stop a worker while a child finalizer is waiting
on an activity and, separately, during the parent finalizer. A replacement worker
receives the same activity identity. The parent records two closures and one
finalizer resolution. Activity execution can repeat, so external targets still
need idempotency or reconciliation.

[Interpreter admission](../../src/Cohesive.Tests/ExecutionKernel/ProcessInterpreterRealizationTests.cs)
rejects targets missing child lineage or durable request recovery. Existing
[authoring tests](../../src/Cohesive.Tests/ExecutionKernel/ProcessComputationAuthoringTests.cs)
check byte equivalence for partition and finalizer lowering separately.
