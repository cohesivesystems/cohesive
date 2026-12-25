---
kind: decision
status: accepted
authority: cohesive.processes.scoped-event-handlers
owners: [cohesive-processes]
applies_to: [cohesive-processes, cohesive-storage, lean, rust]
last_verified: 2026-12-25
---

# Own subscriptions with a Process fork

[Issue #573](https://github.com/cohesivesystems/cohesive/issues/573) covers a bounded
subset of BPMN boundary events and event subprocesses. A review can end normally,
expire, or be withdrawn. While it remains open, reminders and document indexing
can proceed independently.

## Author the scope

In C#, declare one ordinary body with `ForkBranch` and give every other branch a
`handler` of `ProcessHandlerMode.Interrupting` or `NonInterrupting`. Start each
handler with `AwaitMatch` and converge every path at the same
`ProcessJoinPolicy.EventScope` join. Use `Timer` for a delay inside accepted work.
An additional `AwaitMatch` explicitly rearms a non-interrupting subscription.
The [review fixture](../../src/Cohesive.Tests/ExecutionKernel/ScopedEventHandlerTests.cs)
uses two absolute reminder deadlines and a separate wait for indexing.

In Lean, `Workflow.Script.eventScope` takes a named body and a list of named,
mode-tagged scripts. Lower the [same review cases](../../lean/Examples/Proofs/EventScope.lean)
with required durability. The linker checks each scheduled entry and all exits.
The C# fork records roles on its branches. Lean carries the roles on the reciprocal
join, keeping ordinary scheduled branch encodings unchanged. Both use the existing
clause priority and continuation graph. An ordinary race would incorrectly let a
finished reminder win, and could only interrupt after cleanup had already run.

## Lifetime and ordering

1. Admit all branches eagerly. Each branch owns one token, so each handler is
   serial and non-reentrant. Different handlers can overlap. C# registers each
   subscription at a durable cut before the body runs. Address it only after
   registration. Lean starts at the corresponding armed scope.
2. Control cancellation precedes wait processing. Within a set of open waits,
   resolve interrupting subscriptions first, then additional subscriptions, then
   body work. Order peers by ordinal UTF-16 branch identity. Within each wait,
   highest priority wins, then least clause identity, then least emission identity.
   An interrupt racing body completion wins. An additional handler accepted in
   that round may finish.
3. A winning interrupt closes sibling tokens immediately, including running
   handlers, before the interrupt continuation executes. Only that continuation
   may reach the join as winner. A normal body arrival closes idle subscriptions,
   prevents rearming and drains admitted work. Finishing an additional handler
   never selects the scope outcome. Branch failure fails the scope.
4. Cancellation propagates to owned C# children. The join observes local token
   closure. It does not wait for physical child settlement, reverse effects or
   prove that a provider stopped. Follow [owned-child settlement](owned-child-processes.md)
   and reconcile uncertain outcomes before claiming those guarantees.

## Delivery and recovery

Subscriptions receive directed signals and timer expirations. Broadcast fan-out
and inbound reply obligations are excluded. C# checks the instance, attempt,
token, wait occurrence and exact contract. An unaddressed occurrence is missing.
A stale attempt, late delivery to a closed wait, or duplicate follows the existing
AwaitMatch policy. The example rejects stale attempts, observes late arrivals
and reuses prior dispositions. Reusing an emission with different evidence is
a conflict. A new emission for an old occurrence cannot trigger a later wait.

The native C# activation API restores the fork, waits, token positions, input
receipts and child intents from the canonical checkpoint. Inspect `WaitResolved`,
the `scope-interrupted` or `scope-draining` branch selection and `JoinResolved`
in the execution trace associated with Explain. Use the activation API for
external delivery. The autonomous request driver still requires all-joins.
Durable Task rejects the `scopedEventHandlers` guarantee before execution.

Lean's [reference scheduler](../../lean/Cohesive/Portable/EventScope.lean)
runs a linked entry or named scope. Each logical round advances at most one
operation per branch. Its JSON state records the definition reference, attempt,
live labels, captured deadlines and flags, delivery receipts, winner, clause
trace, child outcomes and cancellation requests. Acyclic labels identify
occurrences within an attempt. Callers pin the document and attempt, validate
payloads, report stale and late deliveries and supply validated child outcomes.
A child label identifies the linked invocation, its arguments and deadline.
Cancellation records intent without claiming physical child settlement.

[PostgreSQL execution](../../rust/RECOVERY.md#scoped-event-handlers) uses
a single locked suspension with independent registration addresses. The Rust
host replays captured activation times, clause decisions and deliveries.
Use `workflow_destinations` to inspect open typed subscriptions. Inspect
`resolution.rounds` and `resolution.winner` on the corresponding outbox row
for the activation history. A host-local queue cannot provide this guarantee.

The common executable profile covers finite paths of timers, typed signals
with optional direct flag guards, and durable cuts. A signal can rely on scope
closure instead of an artificial expiry. Ordinary serial typed waits still
require a timer. PostgreSQL rejects late deliveries. Lean and Rust have no
general C# branch program or winner result projection inside these scopes.
Lean models propagated child ownership. PostgreSQL admission rejects child
calls inside a scope. [Issue #1327](https://github.com/cohesivesystems/cohesive/issues/1327)
tracks settlement when interruption races an in-flight child. Serial child
workflows outside the scope keep their existing recovery contract.
[#575](https://github.com/cohesivesystems/cohesive/issues/575) covers the
separate end-to-end recovery qualification.

## Verification

Run `dotnet test src/Cohesive.Tests/Cohesive.Tests.csproj -c Release --filter FullyQualifiedName~EventScope`.
The tests compare the reference and native decisions and restore a fresh
in-memory store from JSON after each step. From `lean/`, run
`lake build Examples.Proofs.EventScope Examples.Proofs.Workflow` for the linked
review examples, replay checks and existing workflow regressions.
From `rust/`, run `cargo test --locked --features databases --lib`. After
packaging, `python3 lean/Tests/Parity.py --postgres` from the repository root
also exercises the review deployment on an isolated PostgreSQL instance.
