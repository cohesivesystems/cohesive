# Cohesive.Processes

[Compensate or cancel committed work](processes.md)

[Resume durable work after a crash](durable-execution.md)

`Cohesive.Processes` describes typed workflows that coordinate Relations, Transitions, requests, events, signals,
waits, parallel work, recurrence, and terminal outcomes without binding the workflow to one runtime.

[Atomic process scopes](../../docs/decisions/atomic-process-scopes.md) let a finite process declare
its required isolation with `metadata.RequireAtomicity(ProcessIsolation.Serializable)`. The PostgreSQL
binding executes mapped transitions and point reads in one transaction. A bodyless subject command
can use `ServiceMutation.ForSubject` to generate the process.

[Declarative machine reactions](Machines/README.md) select committed entity movements and lower typed
target-command projections into ordinary Processes. The tender example demonstrates receipt-backed
completion, target guard rejection and exact-operation recovery.

Canonical execution IR declares `IImmutableExecutionDefinition`, so repeated typed reads share
document-owned immutable decoding. Integrity, canonical-wire, contextual semantics, and deployment
admission remain independently validated. See [immutable execution preparation](../../docs/performance/immutable-execution-preparation.md).

## Install

```bash
dotnet add package Cohesive.Processes
dotnet add package Cohesive.Analyzers
```

`Cohesive.Analyzers` supplies the expression-first C# source generator. Add it as an analyzer reference when using
project references.

## Try a checkpoint locally

In a .NET 10 console project with `Cohesive.Processes` installed, replace `Program.cs` with
the following code and run `dotnet run`. It prints `True` when the checkpoint and return
form a valid process. This checks the definition locally. Persisting and resuming a
checkpoint requires a runtime host.

```csharp
using System;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.IR;

var metadata = new ProcessAuthoringMetadata(
    new("orders/checkpoint"), new("1"), new("save"), ProcessRecoveryPolicy.ContinueAttempt,
    new(new("example", "1"), new("Program.cs"), DocumentOrigin.User));
var workflow = ProcessAuthoring.Create<string, string>(metadata, process =>
{
    process.DurableCut(new("save"), process.Edge(new("save"), "next", new("finish")));
    process.Return(new("finish"), process.Input.Value);
});
Console.WriteLine(workflow.IsValid);
```

## Declare atomic processes together

Use `Process.Atomic` from `Cohesive.Processes.Authoring` to declare several commands
on one top-level, non-generic partial class. Here the class owns the typed
`Lines`, `Cancel` and `Credit` declarations. The [executable cancellation example](../Cohesive.Tests/Postgres/AtomicLambdaTests.cs)
includes their definitions and PostgreSQL bindings.

```csharp
internal sealed partial class OrderCommands
{
    void Declare()
    {
        Process.Atomic<string, Admission>("CancelRemainder", async (process, id) =>
        {
            var line = await process.PointRead(Lines, id);
            if (line.Entity == null)
                return Admission.Missing;
            var outcome = await process.TryTransition(Cancel, id);
            if (outcome == Cancellation.Replay)
                return Admission.Accepted;
            if (outcome != Cancellation.Applied)
                return Admission.Conflict;
            await process.Transition(Credit, process.RequireValue(line.Entity.Sku), process.RequireValue(line.Entity));
            return Admission.Accepted;
        }, id: "shop/cancel-remainder");
    }
}

```

Read `new OrderCommands().CancelRemainder` for the generated, cached
`ProcessModel<string, Admission>`. Bind its `Definition` and `Dependencies` as for
a class-based model. The private parameterless instance method is syntax only.
Calling it throws. The generator reads each direct declaration statement and
lowers the inline async block through the same parser and IR builder as
`ProcessModel.Execute`. Use immutable declaration members for dependencies.
Invocation data belongs in the second lambda parameter.

The first argument names the generated public property. Use a unique constant
C# identifier. The semantic ID defaults to the namespace-qualified class and
property name. Give it an explicit `id` to preserve identity across renames.
The default revision is `"1"`, isolation is `ProcessIsolation.ReadCommitted`
and recovery is `ContinueAttempt`. Override `revision` and `isolation` with
constants. The binding must support the requested atomic scope.

This example stores the SKU and remaining quantity on one order line.
PostgreSQL locks that line during the point read. The transition records
the remainder, or returns a replay or conflict outcome. Only a fresh
cancellation credits the locked quantity. A rejected credit aborts the whole
transaction. A separate reservation collection would require a different
read plan.

## One process per instance

Tag a partial `ProcessModel<TInput, TResult>` subtype with `[Process(id: "orders/fulfill", revision: "1")]`
and override `protected async ProcessTask<TResult> Execute(ProcessContext process, TInput input)`.
The existing generator lowers this syntax-only method, supplies metadata/provenance, and the inherited
`Definition` prepares once on first access. Constructor-supplied immutable declarations may be referenced
through fields/properties; invocation input may not select an exact dependency. Complete construction before
accessing Definition. Faulted preparation is cached. A process type must not also carry GenerateProcessDefinition.
The class-level attribute declares recovery policy; ephemeral/durable runtime selection remains a separate binding.

`Dependencies` retains typed transitions and explicit `EntityPointRead<TEntity,TInput,TResult>` recipes invoked
by Execute, including discarded statement-form transition results. Both transition forms share attachment lowering.
Dependencies use the same freeze-once AuthoringState lifetime as Definition, caching success or failure per instance. Native hosting can consume them
through `IProcessDependencyReceiver`; no repository is resolved during generation. Raw references and arbitrary
hosted queries remain explicit adapter obligations. The point-read recipe retains an existing hosted-query
contract and explicit entity/key/result attachments; it does not infer cardinality from a method name.

For the common key-based read, use the entity declaration at the process call site:

```csharp
var stock = await process.PointRead(domain.Inventory, input.Sku,
    policy: new ProcessReadPolicy(timeout: TimeSpan.FromSeconds(2)));
if (stock.Entity == null)
    return new FulfillmentResult("Rejected", "Inventory does not exist.");
```

No read field, result delegate, or hand-authored query metadata is needed. The library derives a stable
entity-named read identity and a revision from the canonical entity definition plus read protocol version.
Preparation is cached for the entity handle's lifetime. A concrete `EntityPointReadResult<T>` envelope
carries nullable `Entity`, so absence is a successful observation, not an exception or retry condition.
Projection and absence handling are ordinary authored process expressions. The generator retains the
exact read dependency; hosting still checks repository identity and its fixed trusted partition.
Independently declared hosted-query attachments remain available through `EntityPointRead`.

`ProcessReadPolicy` is canonical call-site data. Its timeout is a **total cooperative deadline** across
all attempts and delays. The asynchronous interpreter uses the operation context's time provider and
cancellation, and awaits host quiescence. It does not abandon ongoing work or promise forced termination.
A policy with `maxAttempts > 1` must explicitly list `retryableFailureCodes`; only returned structured
adapter failures with those codes are retried. For example, a binding that classifies temporary unavailability
as `inventory.busy` can select that code with a finite budget and `retryDelay`. Exceptions, cancellation,
and unselected failures propagate without retry. Repository SDK exceptions are not automatically classified.
Retries never apply to transitions or requests merely because they follow this read.

The final observation is materialized once per occurrence during activation re-entry. By default,
`progress: ProcessReadProgress.ActivationLocal` retains attempts only in memory. To require restart recovery:

```csharp
var stock = await process.PointRead(domain.Inventory, input.Sku,
    policy: new ProcessReadPolicy(timeout: TimeSpan.FromSeconds(20), maxAttempts: 3,
        retryDelay: TimeSpan.FromSeconds(2), retryableFailureCodes: ["inventory.busy"],
        progress: ProcessReadProgress.Durable));
```

This demand is part of the fingerprint and target capability inventory. Ephemeral execution rejects it at
setup. Durable Task realizes it using its existing activity history and durable timers: replay reconstructs
the attempt count and original deadline, consumes recorded failures and observations, and resumes backoff.
It does not replay an already completed database read against newer data. An interrupted activity can be
redelivered before its completion is recorded; this is observational at-least-once access, not an exactly-once
physical-read guarantee. `maxAttempts` bounds logical attempts, not provider calls caused by redelivery.

The durable deadline includes queue time. An expired activity does no database IO; a running read receives
cooperative cancellation and is awaited until it quiesces. The timeout is therefore not a guaranteed wall-clock
completion time. Deadline exhaustion yields `processes.read.deadlineExceeded`; worker shutdown still uses the
scheduler's activity-redelivery path. Arbitrary exceptions are not semantic retry decisions. The attempt protocol
retains scheduler history rather than creating a second repository or reusing mutation receipts.
Synchronous evidence ports must explicitly declare policy support (and durable progress support when demanded),
or the plan is rejected before any host operation. These read policies never enable automatic mutation retry.

The standalone factory style below remains supported and uses the same lowering path.

### Variable-size atomic baskets

One model and one binding can consume several basket lengths. Declare the maximum
on a Boolean atomic process. For example, with typed transitions and a basket
containing a header and a `Line[] Lines` property, an order can use two loops.

```csharp
[Process("shop/place", "1", AtomicIsolation = ProcessIsolation.ReadCommitted, MaxForEachItems = 16)]
sealed partial class Place : ProcessModel<Basket, bool>
{
    protected override async ProcessTask<bool> Execute(ProcessContext process, Basket input)
    {
        foreach (var line in input.Lines)
            await process.Transition(Take, line.Sku, line);
        await process.Transition(Submit, input.Header.Id, input.Header);
        foreach (var line in input.Lines)
            await process.Transition(Hold, line.Id, line);
        await process.Transition(Enqueue, input.Header.Id, input.Header);
        return true;
    }
}
```

* Each loop visits the same one-dimensional input array property in order. Use
  straight-line awaited `Transition` statements with input and inferred node IDs,
  then a terminal return. Other enumeration, branching inside the loop, nested
  loops, explicit occurrence IDs and continuing on rejection are unsupported.
* An empty array skips the loops and runs surrounding statements. Enforce any
  nonempty business rule separately. An input over the declared maximum reaches
  a failed terminal with `false` before any transition. A rejected transition
  rolls back the transaction and retains the executed prefix of the trace.
* A single canonical `Match` on length selects an ordinary transition chain.
  The compiler emits indexed projections and gives each occurrence its own ID.
  This keeps operation evidence, source attribution and existing PostgreSQL
  grouping rules. There is no runtime enumeration of application objects.
* The explicit limit is 1–16. Choose the smallest adequate bound. For a bound
  of N, each loop statement produces N(N+1)/2 transition nodes at definition
  time. Only the selected chain executes. Changing the bound changes the
  canonical definition. Revise the process when changing this contract.

## Author a Process

Human-written Processes use ordinary asynchronous structure. Local node identities are deterministic conventions and
do not appear in the common authoring path:

<!-- <docs:sequential-process> -->
```csharp
[GenerateProcessDefinition(nameof(Run))]
public static partial class FindCustomerProcess
{
    static async ProcessTask<CustomerResult> Run(
        ProcessContext process,
        FindCustomerInput input)
    {
        var customer = await process.Query(
            CustomerRelations.ByEmail,
            input);

        return customer;
    }
}
```
<!-- </docs:sequential-process> -->

`CustomerRelations.ByEmail` is a typed canonical Relation handle. It remains authoritative for its input, result,
identity, revision, and fingerprint; the Process call site does not repeat them.

The generated `Define` factory materializes a canonical Process document. The annotated method is syntax inspected by
the generator and is never invoked as an application callback. No delegate, closure, suspended CLR state machine, or
ambient service survives into the persisted definition.

Generated comparisons and switch cases use the enum contract's serialized values.
For example, with `JsonStringEnumConverter<SubmissionStatus>` and
`[JsonStringEnumMemberName("OrderArchived")] Archived`, both
`status == SubmissionStatus.Archived` and `case SubmissionStatus.Archived:`
match the wire string `OrderArchived`. An enum without a converter uses its
declared member names.

The same rule applies to constant casts, including ones stored in locals or
compared with nullable inputs. If `Archived = 1`, then `var archived = (SubmissionStatus)1;`
and `status == archived` compare against `OrderArchived` even when `status` has
type `SubmissionStatus?`. An explicit conversion back to an integer stays numeric.
The generator diagnoses undeclared enum constants, duplicate underlying values
and duplicate effective wire names when it emits an enum constant. Custom
converters cannot supply a statically known enum catalog. Regenerate existing
process definitions to pick up corrected constants.

### When to use `process.Unreachable<T>()`

Use this source-only marker to satisfy C# definite-return analysis **after every
Process path has already terminated**, for example after an exhaustive request
whose handlers all return. The generator erases it. A reachable marker produces
`COHPC003`, even if the application expects the branch to be impossible.

For a missing entity, decide the domain result explicitly. For example, if a
missing setting must block admission, write `if (setting.Entity == null) return Admission.Conflict;`.
If the row must always exist, initialize it before serving requests and use
`process.RequireValue(setting.Entity)` to consume a required value. An assertion
does not create the row.

## Handling a rejected command in an atomic Process

Use `Transition` when a refusal must roll back prior writes. Use `TryTransition` for a refusal
the Process can handle. For example, confirming an already confirmed order can be a successful replay.
Returning a conflict value normally commits earlier writes. An explicit `process.Fail(conflict)`
rolls back and creates a failed terminal. See [how the prepared HTTP route handles each case](../adapters/Cohesive.Adapters.AspNet/README.md#inspectable-atomic-subject-post).

```csharp
var changed = await process.Transition(domain.Confirm, input.OrderId,
    onRejection: TransitionRejection.ReturnOutcome);
if (!changed)
    return Admission.AlreadyConfirmed;
return Admission.Confirmed;
```

This is equivalent to `await process.TryTransition(domain.Confirm, input.OrderId)`, including the generated node identity.
Omitting the policy or specifying `TransitionRejection.Abort` stops on rejection, even if
the author checks the result on the next line. The policy must be a compile-time constant.
The result is the transition's own outcome. A Boolean result is tested directly with
`if (!changed)`. Only the separate receipt-bearing API wraps an outcome with a receipt.
A `PointRead` may find no entity. Decide what absence means in the Process.

```csharp
var card = await process.PointRead(Cards, input);
if (card.Entity is null) return Admission.Missing;
if (!card.Entity.Active) return Admission.Conflict;
```

With nullable analysis enabled, the generator uses C# flow information on the same read
or an immutable alias. An early exit, a conditional arm or the right side of
`card.Entity != null && card.Entity.Active` can prove presence. Only the receiver
is required. Nullable members keep their own contracts. Suppression (`!`) alone is
not a guard. Use `process.RequireValue(card.Entity)` for an explicit runtime assertion.

For a direct non-nullable value property, `card.Entity?.Active ?? false` also works.
The fallback is evaluated only for a missing row. A stored false or zero is retained.
These forms use existing Process expressions. Regenerating a definition can change its
fingerprint, so review revisions before replacing a definition with active instances.

Give refusals distinct values if the caller needs to tell
them apart. Only a rejection with no commit requirement can continue. A rejection that retains an
emission requires a commit. PostgreSQL local bindings already reject emitting plans during setup.
If a commit-requiring rejection reaches the atomic decision handler, it aborts with
`processes.atomic.rejectionRequiresCommit`. On successful completion earlier changes commit. A missing subject, create conflict, denied
resource or storage fault still aborts. Check existence separately when absence has business meaning.
The invocation's `returnRejection` flag participates in the Process fingerprint. It requires an atomic
root, no commit receipt on that invocation and a target supporting `typedTransitionRejection` (PostgreSQL).

## What you can express

- Typed Relation reads and queries, Transition invocations, and request/effect protocols.
- `if`, exact `switch`, Choice and Match, typed returns, and authored failures.
- Durable events, signals, timers, waits, and deterministic arbitration.
- Fork/Join, [scoped event handlers](../../docs/decisions/scoped-event-handlers.md), child Processes, bounded partitions, and bounded recurrence.
- Cancellation finalization, compensation requirements, retries, and recovery policy.
- Static validation, capability realization, simulation, reference execution, and durable-runtime interpretation.

## Compensate committed requests

Declare a scope inside an existing `ProcessModel.Execute`. In this shipping example the warehouse
reserves inventory and the bank authorizes payment before the carrier books a shipment.

```csharp
var scope = process.Scope("shipping", bindings, ShippingOutcome.InterventionRequired)
    .CompensateOnFailure();

var reservation = await scope.Effect(reserve, order, compensate: release,
    onRefused: ShippingOutcome.Rejected, id: new("reserve"));
if (reservation == "short")
    return process.Fail(ShippingOutcome.OutOfStock);

var authorization = await scope.Effect(authorize, order, compensate: revoke,
    onRefused: ShippingOutcome.Compensated, id: new("authorize"));
if (order == "withdraw")
{
    await scope.Compensate();
    return ShippingOutcome.Withdrew;
}

await scope.Effect(book, order, onRefused: ShippingOutcome.Compensated, id: new("book"));
await scope.Complete();

await process.EmitEvent(booked, reservation);
return ShippingOutcome.Completed;
```

| Trigger | Recovery and outcome |
|---|---|
| Reservation refused | Fails with `Rejected` without releasing anything |
| Short reservation | Releases inventory and fails with `OutOfStock` |
| Withdrawal after authorization | Revokes payment, releases inventory and returns `Withdrew` |
| Booking refused | Revokes payment, releases inventory and fails with `Compensated` |
| Booking succeeds | Closes the scope, emits the booking event and returns `Completed` |
| A later step fails after completion | Leaves the booking and its earlier commitments intact |
| Correction refused | Fails with `InterventionRequired` before releasing earlier dependencies |
| Ambiguous effect or correction | Waits for reconciliation or escalation before proceeding |

A definitive refusal of a scoped request unwinds all earlier commitments still owned by the scope and its ancestors.
`CompensateOnFailure()` extends recovery to authored failures and termination.
At the root, use `await scope.Compensate()` immediately before a return to request recovery explicitly.
An explicit request followed by `return process.Fail(...)` unwinds once.
The application owns the result type and the outcome names.

Give each provider protocol one result attesting commitment and typed failures that guarantee
no commitment. The correction takes the entire committed receipt, including every key it needs.
Supply a durable binding catalog built with `BindDurably` and use the same bindings for execution.
Providers must honor the declared idempotency keys, reconciliation lookup and retention window.
A timeout or lost response cannot establish refusal.

The generator emits ordinary Process request nodes. Each exit gets a reverse path through
the receipts available at that point. With N paired effects, the refusal paths alone generate
N × (N − 1) / 2 corrective requests. A final booking refusal adds N more. The generator warns
with `COHPC008` above 128 corrective request nodes across all exits. This counts the static
graph, independent of how many requests run for one order. Use
[compensation inspection](#inspect-compensation) to distinguish confirmed recovery from intervention.
A worker restart resumes the durable attempt. A crash alone does not trigger compensation.

Use one root scope in the Process body with `ProcessRecoveryPolicy.ContinueAttempt`.
Register effects on the straight-line path. Branches can request recovery or return early.
Only confirmed receipts participate in compensation. By default the scope runs
from its declaration to process exit. To continue with independent work, call
`await scope.Complete()` once in the root body. Completion ends recovery ownership on the
success path. Receipt values stay readable and the process can now emit events, send replies
or run transitions. A later failure cannot trigger the completed scope's corrections.
Reusing the scope or completing it conditionally produces a compiler error.

Completion is a control-flow boundary. It adds no database commit, durable checkpoint or
atomic publication guarantee. Use the ordinary event delivery and recovery policies for
downstream work.

Inside the scope, the generator rejects plain `process.Effect` calls, child invocations,
entity transitions, event emission, signal sends and replies. A transition receipt alone
does not specify a correction. Put independent work outside the scope or express reversible
work as a scoped request with its own correction. Reads and durable cuts can still occur
between effects.

An unpaired final effect must lead directly to a successful return or `scope.Complete()`.
Atomic database scopes cannot include these effects.
Corrections are observable operations and provide no global isolation.
See the [executable shipping fixture](../Cohesive.Tests/ExecutionKernel/ProcessCompensationScopeTests.cs).

### Reverse independent effects together

Once stock is reserved, the bank can authorize payment while the carrier holds a slot.
Booking needs both. Declare that dependency by putting the independent requests in one
group between the reservation and booking.

```csharp
var shipping = process.Scope("shipping", bindings, "review")
    .CompensateOnFailure()
    .CompensateOnCancellation("cancelled");
var stock = await shipping.Effect(reserve, order, release, "unavailable");
await shipping.Parallel([
    shipping.Branch("payment", authorize, stock, revoke),
    shipping.Branch("carrier", hold, stock, drop)
], "declined", id: new("checkout"));
var label = await shipping.Effect(book, order, unbook, "no carrier");
await shipping.Complete();
return "shipped";
```

| What happens | Recovery |
|---|---|
| Payment refused, carrier reply lost | Reconcile the hold. Drop the slot only if confirmed, then release stock. |
| Both refuse | Release stock without issuing either group correction. |
| Booking refused | Revoke payment and drop the slot in parallel. Release stock after both confirm. |
| One reversal refused | Wait for its sibling. Stop at `review` and retain stock. |
| A result stays ambiguous | Keep the original operation for reconciliation or intervention. Never infer refusal from a timeout. |

Use at least two uniquely named inline branches. Each takes its own typed request and
correction. The group owns the receipts and exposes no individual return values.
Receipt and acknowledgement contracts must require non-null results. The group ID and
branch names participate in durable identity. Keep them stable across replay.

A fully committed group reverses as one dependency level. A partially committed group
checks its members in reverse ordinal name order, skipping refusals and stopping at the
first refused correction. The local `RunRequestsAsync` driver admits sibling requests
and dispatches one at a time. The Durable Task worker can execute both concurrently.
Groups support nested ownership and explicit failure recovery. No isolation or global
rollback is implied.

With `CompensateOnCancellation` the checkout waits for every durably emitted request.
If cancellation arrives after payment was emitted but before the carrier request was
emitted, the carrier never receives a request. A confirmed payment still needs revoking.
If both requests were emitted, the group waits for both outcomes before reversing any
receipts. A lost reply keeps the shipment in `Cancelling` pending reconciliation.

Cancellation during reversal finishes the outstanding corrections exactly once in
the plan, including siblings still waiting to be emitted. Providers still need durable
deduplication or reconciliation. Stock stays reserved until all required corrections
confirm. A refused correction ends in `CancellationFailed` with the intervention result.

See the [parallel shipping tests](../Cohesive.Tests/ExecutionKernel/ParallelCompensationTests.cs)
for nested ownership, replay, native restart and scheduler overlap.

### Replace an authorization while keeping inventory reserved

Open a child when a process may need to undo just the most recent group of effects.
Here the warehouse keeps the stock reservation while the bank reverses the first authorization.

```csharp
var shipping = process.Scope("shipping", bindings, ShippingOutcome.InterventionRequired)
    .CompensateOnFailure();
var stock = await shipping.Effect(reserve, order, release, ShippingOutcome.Rejected);

var provisional = shipping.Nested("provisional");
var initial = await provisional.Effect(authorize, order, revoke, ShippingOutcome.Compensated);
await provisional.Compensate();

var payment = shipping.Nested("replacement");
var replacement = await payment.Effect(authorize, order, revoke, ShippingOutcome.Compensated);
await payment.Complete();

await shipping.Effect(book, order, onRefused: ShippingOutcome.Compensated);
return ShippingOutcome.Completed;
```

- `provisional.Compensate()` reverses only the child's receipts, newest first. The parent
  resumes after confirmed reversal. A lost response requires reconciliation. A refused
  reversal stops for intervention before another authorization can start.
- `payment.Complete()` transfers its receipts to the immediate parent. If booking fails
  definitively, shipping revokes the replacement and releases inventory. It never revokes
  the provisional authorization twice.
- A refusal inside a child unwinds the whole active chain. With `CompensateOnFailure()`,
  an authored failure inside a child does the same.

Use unique constant child names and open and close children in the straight-line body.
Only the innermost scope can issue effects. Each child inherits the root bindings, failure
policy and intervention outcome. Give each child effect a correction and close the child
before returning success. Only completion of the root ends recovery ownership.

### Cancel a shipment with confirmed receipts

Use `CompensateOnCancellation` on the root scope to handle an accepted cooperative
`CancelProcessCommand`. Choose a result that identifies cancellation separately from
ordinary failure and intervention.

```csharp
var shipping = process.Scope("shipping", bindings, "review")
    .CompensateOnFailure()
    .CompensateOnCancellation("cancelled");
var stock = await shipping.Effect(reserve, order, release, "unavailable");
var payment = shipping.Nested("payment");
var authorization = await payment.Effect(authorize, order, revoke, "declined");
await payment.Complete();
var booking = await shipping.Effect(book, order, unbook, "no carrier");
await shipping.Complete();
return "shipped";
```

A durably emitted request is already an obligation. Cancellation can still dispatch
or reconcile that request, even if the provider has yet to see it. The worker settles
the exact occurrence and starts no subsequent forward step. If the customer cancels
while authorization is pending, the outcome determines which receipts can be reversed.

| Evidence | What happens |
|---|---|
| Bank confirms authorization | Revoke the payment, then release stock |
| Bank definitively refuses authorization | Release only stock |
| Reply lost | Reconcile using the original identity. Keep control in `Cancelling` until resolved or escalated for intervention |
| Cancellation arrives during a reversal | Settle that reversal once, then continue with earlier receipts |
| Reversal refused | Stop at `CancellationFailed` with the intervention result |
| All corrections confirmed | Finish as `Cancelled` with the declared cancellation result |

When lookup cannot settle an ambiguous request and its policy escalates, a trusted
host can use `DurableOperationReferenceExecutor.GetRecoveryIntent(operation)` to
identify the exact attempt. Authorize the operator and verify the provider decision
against the intent's request and deduplication key before calling
`runtime.ResolveEscalationAsync(context, plan, instanceId, intent.Identity, outcome, evidence)`.
Supply the reply origin if required. Keep the same outcome, evidence and identity
when retrying an uncertain commit. After admission, resume `RunRequestsAsync`.
A confirmed refusal remains final. Never infer a successful reversal from an outage.

Before the first emission or after root completion, cancellation has no scoped receipts
to reverse. A timer or ordinary request after `Complete()` therefore cancels immediately.
While settling a scoped request, retrying the same cancellation keeps the existing wait.
A different cancellation command is rejected.

Stopping a worker or cancelling a .NET call leaves durable recovery to the
next worker. Neither action requests business cancellation.

Each cancellable request needs a correction. When the final operation is irreversible,
use `await scope.Finish(release, ticket, onRefused: "compensated")` to close the
cancellation window before dispatch. A definite refusal still reverses the earlier
receipts. The final request has no cancellation route. Use conditional cancellation
at the host boundary, since an unconditional Process cancel outside a protected
wait can terminate without undoing it. Keep reads,
timers and other waits outside it. Nested scopes and `scope.Parallel` groups are
supported. This excludes arbitrary forks, partitioned work, child invocations and a separate
`process.OnCancellation` finalizer. The [shipping tests](../Cohesive.Tests/ExecutionKernel/ProcessCancellationCompensationTests.cs)
exercise cancellation, concurrent replies, reconciliation and restart.

### Inspect compensation

After a booking refusal, an operator needs to know whether payment was revoked
and whether stock is still reserved. Inspect the exact compiled revision.

```csharp
var report = plan.InspectCompensation(decision.State);  // Reference interpreter
var restored = checkpoint.InspectCompensation(plan);   // Native durable store
var scheduled = result.InspectCompensation(plan);       // Durable Task result
```

For a retained scheduler execution, use the physical instance ID. A failed root
orchestration can still have a durable terminal handoff containing all its receipts.

```csharp
var repository = new DurableTaskProcessExecutionRepository(client);
var (state, evidence) = await repository.GetCompensationAsync(context, instanceId, plan);
if (evidence is { HasScopedRequests: true })
{
    foreach (var effect in evidence.Effects)
        Console.WriteLine($"{effect.Forward.Node.Value} {effect.Forward.Status} {effect.Status}");
}
```

The scheduler read distinguishes `NotFound`, `InProgress`, `TerminalArtifactUnavailable`
and `Available`. Only the last supplies evidence. A live reference decision or native
checkpoint can be inspected between requests. `HasScopedRequests` is false for
unannotated definitions, including older revisions. An empty effect list alone
cannot establish that a prior execution did no work.

| Observation | Meaning |
|---|---|
| `Forward.Status == Confirmed` | The exact request consumed a successful reply. |
| `Status == Eligible` | A confirmed receipt has a reachable correction. Dependencies and guards still apply. |
| `Status == Compensating` | The process has issued a correction and awaits a definitive answer. |
| `Status == Compensated` | The correction consumed its own confirmation. |
| `Unresolved` on a request or correction | Evidence remains inconclusive. Consult the durable operation status and reconciliation count. |
| `RequiresIntervention` | A correction was refused or the supplied ledger records escalation. |

`CorrectionContract` identifies the planned protocol. `Correction` is present only
after issuance. `Trigger` identifies refusal, authored failure, explicit reversal
or cancellation at issuance. A later cancellation preserves the original trigger
of a correction already in flight. `NestedScope` identifies the declaring child
even after it transfers ownership. Rows are sorted by forward node ID, independent
of provider reply order.

A shipment can end `Failed` with every confirmed effect compensated. A successful
replacement can include a reversed provisional payment. Check `Terminal`,
`Cancellation` and each receipt independently. The report contains identities
and outcomes only. It omits payloads, payment details and terminal values.

See the [inspection tests](../Cohesive.Tests/ExecutionKernel/ProcessCompensationInspectionTests.cs)
for the same checkout assertions across all three runtimes.
The [fulfillment recovery guide](../../docs/quality/fulfillment-recovery.md) covers
carrier refusal, withdrawal, lost reversal replies and worker takeover.

### Inspect nested recovery

The plan builder records the current receipt boundary when each child opens. Completing
a child leaves its receipts with the parent. Compensating the child detaches only those
receipts and builds ordinary corrective requests. Neither `Nested()` nor `Complete()`
adds a node or a durable checkpoint, so the trace shows requests and their outcomes
without separate scope-open or scope-close events.

Treat the name passed to `Nested` as a stable identifier. Explicit child reversal puts
that name in the request node IDs, for example `/nested/provisional/compensate/`.
Renaming that child changes the identity of its reversal work. Keep the original
definition available for in-flight attempts and deploy a rename as a new revision.
A child that only completes has no separate reversal path.

## Wait for owned children on cancellation

For a batch such as carrier checks, use `ForEachPartition` with `AwaitAll` and `Propagate`.
Register an exact `OnCancellation` Process on the parent to **wait for child closure**
before acknowledging withdrawal. Without that finalizer, ordinary propagated cancellation
can finish on the parent while children are still closing.

The native adapter can take the compiled parent to bind the typed child protocols.

```csharp
var plans = new ProcessChildPlanCatalog([checkPlan, withdrawalPlan]);
var adapter = new ProcessChildDurableOperationAdapter(childRuntime, plans, parentPlan);
```

Register the adapter and both durable Request bindings on the parent runtime.
The compiled parent replaces the previous list of request references. If different
child protocols run in separate stores, pass `request: check.Request` to restrict an
adapter to one declared protocol. Both runtimes verify the deployed child and terminal
schemas during registration. The token and wait identity are checked at dispatch.

Resume `RunRequestsAsync` with the original start receipt. A cycle can consume every
ready closure together. A child still awaiting a provider can require additional
dispatch or reconciliation cycles. Inspect the parent control mode and child closures
before reporting cancellation. Provider reconciliation remains separate.

See the [owned child decision](../../docs/decisions/owned-child-processes.md) and
[executable carrier checks](../Cohesive.Tests/ExecutionKernel/OwnedChildScopeTests.cs).

## Identity and durability

Conventions are appropriate for local structural nodes. Explicit occurrence identities remain available when an
external protocol, persisted history, or evolution boundary needs them. Top-level Process identity and revision are
provided when the generated definition is materialized.

The canonical document remains the source of truth. Compiled plans, runtime continuations, durable checkpoints, and
provider histories are interpretations tied to its exact reference.

## Current boundary

The package owns portable Process meaning, compilation, and the reference interpreter. Durable persistence lives in
`Cohesive.Storage`; Azure Durable Task execution lives in `Cohesive.Adapters.DurableTask`. Each runtime declares a
capability closure and must fail before execution when it cannot preserve the requested semantics.

## Continue

- [Internals](INTERNALS.md) covers the complete authoring surface, lifecycle, identity, restricted computation,
  validation, execution, and lowering boundaries.
- [Execution kernel guide](../../docs/EXECUTION_KERNEL_GUIDE.md) explains how Processes compose with other blocks.
- [`Cohesive.Storage`](../Cohesive.Storage/README.md) provides the provider-neutral durable aggregate and runtime.
- [`Cohesive.Adapters.DurableTask`](../adapters/Cohesive.Adapters.DurableTask/README.md) provides the current bounded
  Azure Durable Task interpretation.


Async Process source authoring supports `await process.DurableCut(id: new("prepared"));` when a
workflow must retain acquired/computed bindings before mutations. The generator projects the existing
DurableCutProcessNode and resume edge; it introduces no timer, interaction, new checkpoint format or
execution model. A following operation/terminal is required. Runtime hosts persist the cut through
the existing native checkpoint boundary. Generated/native builder definition and fingerprint
equivalence is covered by ProcessComputationAuthoringTests.

### Ephemeral execution foundation

`EphemeralProcessExecutor` prepares a finite canonical plan for invocation-local execution through
`ProcessReferenceInterpreter.ActivateAsync`. It supports sequential Transition/Query calls and finite
branch selection. It needs no checkpoint store or scheduler; it does not provide restart, deduplication,
background continuation, or whole-definition atomicity. Call `Validate(plan)` to inspect unsupported
construct/atomic-scope diagnostics before constructing the executor. Preparation is shared; continuation,
host observations, timers and cancellation are invocation-scoped. The Process validator excludes free
activation cycles, and this realization excludes durable boundaries, so each observed node occurs at
most once per invocation.

The positive timeout requests cancellation using `OperationContext.TimeProvider`. The executor awaits
host quiescence rather than abandoning a writer, so the budget is cooperative, not forced preemption.
An `EphemeralProcessInterruptedException` preserves canonical returned operation outcomes and receipt
locators, plus the identity of a host operation interrupted without returning evidence. Returned evidence
can confirm a write; missing evidence cannot prove that no write occurred. These values may contain
private data and require the same authorization as the underlying operation. Do not export them as
exception payloads or telemetry attributes. Cancellation never implies rollback or a safe automatic retry.
Hosts remain responsible for resource authorization, concurrency and per-operation commit guarantees.
They must not emit interactions; unexpected emissions fail execution before another host operation runs.

This is the execution foundation for fluent service composition. Service-level lifetime/completion
policy projection, consumer migration remains work in progress. Shared service authoring now lowers
hydration/transition/enrichment into the canonical graph and exposes a terminal HTTP adapter. It is not yet
a claim that the service API offers this execution policy.

`ExecuteAsync` returns `EphemeralProcessResult`: the native decision plus `EphemeralProcessEvidence`.
The same evidence accompanies cancellation (`EphemeralProcessInterruptedException`) and physical failure
(`EphemeralProcessExecutionException`). Returned host outcomes and receipt locators survive a later query
failure; an in-flight node without returned evidence remains uncertain. This shares the canonical
`ProcessOperationResult` values rather than inventing another receipt format. Evidence is invocation-local
and not durable audit storage. Success, semantic failure, cancellation and physical failure never authorize
an automatic mutation retry.

Use `decision.ReadTrace()` to inspect ordered steps by index. On compact ephemeral paths
the view reads recorded selections directly. Each step exposes its identity, source references,
branch and operation metadata. Call `step.ToEvent()` for the complete event including receipts
and interaction data. Longer paths and traces with a private suffix use the same full evidence
as `decision.Evidence`. Reading either form leaves previously acquired views valid.

For a known operation, call `result.Evidence.CompletedOperations[node].RequireValue<T>()`
to read its concrete domain result. The reader prepares the plain JSON projection by CLR type.
It preserves the portable payload and any receipt reference. Failed or undisclosed results
throw. A successful point read with no matching entity still returns a wrapper whose
`Entity` is null. A decoded step alone cannot confirm a transaction commit.

Ephemeral admission uses `ProcessInterpreterRealizationCompiler`, with its report retained on the executor.
`ProcessExecutionLifetime` is shared by service policy and interpreter inventory; there is no service-local
copy of the lifetime enum. The default inventory remains durable. An ephemeral inventory omits only persistent
lifecycle control and worker evolution; deterministic interpretation, exact identity, trace/explain, payload
handling, explicit durable Requests and atomic-scope demands remain. Unsupported constructs and atomicity
still fail admission. The profile records constrained, invocation-local materialization without restart,
no automatic retry, trusted hosts without interaction emissions, and protected in-memory evidence. These
boundaries do not establish cross-host recovery, outbox delivery, durable audit retention or ACID. The host's
no-emission contract is checked on returned evidence before another operation executes. Profile preparation
is lazy and shared; the exact-plan realization report is prepared with the executor, not per invocation.

## Transition receipt outputs

A Transition's domain result and its physical commit evidence are different contracts. An
`InvokeTransitionProcessNode` may declare an optional `Receipt` output binding alongside the ordinary
continuation output. Builder authoring uses `InvokeTransitionWithReceipt`; C# computation authoring
uses `await process.TransitionWithReceipt<TOutcome, TReceipt>(...)`. The binding becomes visible
on that continuation and persists through native checkpoints like any other portable bound value.
Omission leaves older Process encodings and fingerprints unchanged.

Selecting a receipt requires matching `ProcessDefinitionLink.ReceiptContract` evidence from the host
binding; a link derived only from the domain Transition document makes no such promise. Compilation
rejects a missing or different attestation before invocation. This evidence is an assertion by the
qualified host, not proof that an arbitrary provider implements atomic persistence. A host that returns
a successful operation without its promised receipt causes terminal contract failure before subsequent
steps; returned operation evidence is retained because effects may already have committed.

A receipt locator is not an authorization grant or an entity snapshot. A subsequent relation query can
resolve it through the authoritative receipt provider, check tenant/subject/occurrence affinity and
resource authorization, and project the exact committed entity and token into the public Process result.
This avoids recovering a response by guessing an internal node name or reading a newer entity state.
Storage-backed enrichment and Ari adoption are separate qualification gates; the core tests prove typed
authoring equivalence, link admission, evidence preservation, wire round-trip and serialized-cut resumption.

### Receipt-aware C# declarations

The computation generator projects each member of the syntax-only result into a separate canonical
binding. The pair itself cannot be stored or returned. Existing hosts, admission and observability
consume the same Process IR; there is no additional workflow interpreter.

```csharp
var committed = await process.TransitionWithReceipt<bool, CommitReceipt>(
    transitionReference, input.Id, prepared, id: new("commit"));
if (!committed.Outcome)
    return process.Constant(KnownRejections.Conflict);
var response = await process.Query(enrichmentQuery, committed.Receipt, id: new("enrich"));
return response;
```

The outcome remains the Transition's domain result. The receipt type comes from the host's separate
attested contract. Returning false does not authorize success enrichment. Missing promised receipts
fail execution even when the host may already have performed an effect.

`process.RequireValue(read.Entity).Paused` checks the receiver before selecting a serialized
member. An immutable local such as `var policy = process.RequireValue(read.Entity);` followed
by `if (policy.Paused)` works the same way. A nullable member can still be null. Test for
absence first if it is an expected result. A missing receiver fails evaluation.
`process.RequireValue(nullablePayload)` emits the canonical present/non-null guard. Use it
when a Result branch requires a payload; C# null suppression alone does not assert runtime presence.
`process.Constant(declarationValue)` explicitly captures validated declaration-time data into a portable
constant. It must be a complete Process value expression and cannot depend on invocation parameters or
awaited outputs. No declaration delegate is retained for execution.

Changing from manually authored nodes to generated nodes can change identities and fingerprints.
Version the Process and retain old exact definitions for in-flight work, or drain old work before
deployment. Stable step IDs do not by themselves make two different graphs replay-compatible.

## Compile an authored dependency closure

`ProcessDefinition.GetProcessDependencies()` derives unique, canonically ordered exact child references
from the node table, including ordinary invocations, partitioned work, and cancellation finalizers.
It does not add serialized data or change definition fingerprints. The same projection supplies
validated `ProcessDefinitionLink` dependency evidence.

Call `ProcessStaticCompiler.CompileClosure(roots, documents, externalContext)` to prepare selected roots
without encoding their child order in application code. `documents` is the existing integrity-checked
`ExecutionDefinitionDocumentCatalog`; it resolves exact identity, revision, and fingerprint. The caller
selects deployment roots and provides non-Process links, interaction contracts, and optional shapes.
Process links in external evidence are rejected: the canonical documents own that graph.

Compilation traverses the authored closure iteratively, validates every reachable document through the
ordinary compiler, and shares successful child plans within the call. The strict typed projection decoded
for discovery is reused during semantic validation; envelope checks, canonical-byte round-trip comparison,
and context-dependent diagnostics still run for each compilation. No validation result is cached.
A parent's evidence contains only
its transitive children, not previously compiled siblings. Unselected documents are not compiled.
Missing references, incompatible fingerprints, cycles, invalid definitions, unsupported extensions, and
scope demands fail admission. `FailedDefinition` identifies the failed reference and `Validation`
retains structured diagnostics. `Plans` is empty on failure and ordered bottom-up on success.
No I/O, target qualification, global cache, or persisted dependency model is introduced. Callers own
cross-call preparation lifetime and must still qualify plans for their physical target.

For example, when two roots invoke the same child, callers previously supplied validated child links
and arranged compilation manually. Closure compilation derives both edges and prepares the child once.
`ProcessClosureCompilationTests` qualifies this diamond, root selection, duplicate calls, canonical
plan equivalence, external-authority conflicts, and resolution/validation failures. The reusable graph
operation belongs in Cohesive; product root policy and runtime adapter admission remain in Ari.

## Bounded native query dependencies

`ProcessQuery<TInput, TResult>` attaches an existing `RelationQuery<TInput, TResult>` to generated process authoring. It requires a projection revision, positive complete-result row/byte bounds and explicit consistency. Its derived observational hosted contract retains the exact native-query dependency and portable acquisition configuration. The typed result projection stays attached to the original native query.

Use `await process.Query(read, input)` in a process computation. Generated dependencies contribute the native query to service storage admission. Hosts bind through `IServicePersistence` so existing adapter preparation owns placement, result completeness, consistency and limits. A repository-only binding fails explicitly for a process that requires a native query. Preparation rejects a foreign reader definition or a weaker consistency guarantee, and invocation forwards cancellation to the reader.

## Exactly one relation row

Use a direct array query for flat rows. Declare cardinality on the dependency
and consume a scalar row in the generated process.

```csharp
ProcessQuery<string, ReservationRow> reservation =
    ProcessQuery.ExactlyOne(queries.Reservations, new("1"), maximumBytes: 65536);
// Inside the async process block
var row = await process.Query(reservation, orderId);
```

The hosted contract records a distinct exactly-one implementation, the scalar
output, query fingerprint and one-row budget. PostgreSQL checks for overflow
and aborts the transaction on a missing or duplicate row. The prepared result
reports IsCardinalityMismatch. A byte limit or authorization failure remains
a fault. Use a point read when competing writers must serialize on the parent.

### Distinguish missing and ambiguous rows

Use a filtered direct array query without paging. PostgreSQL requests at most
two rows. No sort is necessary since a duplicate never yields a selected row.
The decoded byte limit applies even when the second row proves ambiguity.

```csharp
ProcessQuery<string, QueryMatch<ReservationRow>> matches = ProcessQuery.Match(queries.Reservations, new("1"), maximumBytes: 65536);
// Inside Process.Atomic, capture the dependency as a field on the declaring type.
var match = await process.Query(matches, orderId);
if (match.IsAmbiguous)
    return Outcome.Ambiguous;
if (match.Row == null)
    return Outcome.Missing;
var quantity = match.Row.Quantity;
```

After a direct null check on a local result's Row or Entity, the generator
requires presence for non-nullable fields on the proven branch, including
after an early return. For nullable fields or indirect checks, handle absence
explicitly. Use process.RequireValue only when absence should fail. A normal return
commits preceding writes. Check cardinality before writing when a business
refusal must leave state unchanged. Access denial or an exceeded byte limit
aborts the atomic process. See AtomicLambdaTests for a live PostgreSQL example.
