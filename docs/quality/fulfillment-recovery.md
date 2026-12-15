# Fulfillment recovery

An order reserves stock, authorizes payment and asks a carrier to book a shipment.
If the carrier refuses, the warehouse must keep the stock reserved until payment
reversal is confirmed. A customer can also withdraw while authorization is in flight.

The [authored process](../../src/Cohesive.Tests/ExecutionKernel/ProcessCancellationCompensationTests.cs)
uses a nested payment scope. Completing it transfers responsibility for the authorization
to the shipping scope. Each correction consumes its own confirmed receipt.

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

## Common checks

[One fixture](../../src/Cohesive.Tests/ExecutionKernel/FulfillmentRecoveryTests.cs)
runs these cases on the reference interpreter, native runtime and Durable Task emulator.
It compares the actual requests, correction payloads and
[receipt evidence](../../src/Cohesive.Processes/README.md#inspect-compensation)
with an independent call sequence. Each request must match the admitted revision,
attempt and provenance. Each consumed reply must belong to a distinct occurrence.

| Incident | Required recovery | Final evidence |
|---|---|---|
| Carrier refuses | Revoke payment, then release stock. Never cancel a refused booking. | Failed shipment, both effects compensated |
| Carrier refuses and payment reversal is refused | Stop before releasing stock. | Failed shipment, intervention required |
| Customer withdraws during authorization | Settle the outstanding request. On late success revoke payment and release stock. Never book. | Cancelled only after both corrections succeed |

## Recovery boundaries

- **Native restart.** Count aggregate commits in an uninterrupted run. Inject one
  failure immediately before or after each commit in separate runs, including
  dispatch, acknowledgement persistence and terminal closure. For withdrawal the
  sweep starts at the cancellation command. Recreate the runtime with the same
  claimant and compare every receipt with the uninterrupted execution. Duplicate
  deliveries must keep the same request, attempt, fence and deduplication key.
- **Worker takeover.** Lose the acknowledgement after the provider reverses payment.
  A second claimant must wait for the lease to expire. The original reversal then
  needs reconciliation. Provider confirmation allows release. An inconclusive
  lookup leaves the process open for intervention with stock still reserved.
- **Durable Task.** Lose the reversal reply in each scenario. Read the final report
  through the scheduler repository, including the retained handoff for a failed
  orchestration. Live executions have no terminal report.

The native sweep uses the in-memory store's atomic commit fault hook. The provider
ledger survives runtime replacement in the test. This demonstrates behavior with
provider deduplication and reconciliation. It cannot establish exactly-once delivery,
global rollback or transaction isolation. Scheduler reply loss and native store faults
exercise different boundaries.

## Target requirements and BPMN coverage

The [admission tests](../../src/Cohesive.Tests/ExecutionKernel/ProcessInterpreterRealizationTests.cs)
remove `durableRequestRecovery`, `externalEffectDelivery` and `receiptCancellation`
one at a time. Each omission must identify the affected requests before execution.
Use the compiled requirement inventory for the full target contract.

| BPMN concept | Qualified behavior | Limit |
|---|---|---|
| Service task | Typed request with a committed or refused outcome | Requires a durable binding and provider evidence |
| Compensation handler | Reverse confirmed effects in dependency order | A refused reversal can stop earlier releases |
| Embedded subprocess | Nested payment receipts transfer to the parent | No isolation or independent child lifetime |
| Interrupting event | A cancellation command blocks new business work and drains outstanding receipts | Directed control only |
| Timer boundary | Existing onboarding tests restore a review wait, let a higher-priority decision beat a due timer and separately let the timer win | Deadline resolution is local to one wait |
| Non-interrupting event subprocess | Pending | An update must start a handler while the same checks keep running |
| Interrupting boundary on owned work | Pending | Withdrawal must settle both children, including completion racing cancellation |

## Carrier onboarding still to qualify

The [Motion DQ process](../../src/Cohesive.ExecutionKernel.TestFixtures/MotionDq/MotionDqProcess.cs)
and its [durable tests](../../src/Cohesive.Tests/ExecutionKernel/MotionDqDurableProcessConformanceTests.cs)
already exercise a restored fork, manual fallback and review deadlines.
The [child adapter tests](../../src/Cohesive.Tests/ExecutionKernel/ProcessChildDurableOperationAdapterTests.cs)
cover preventing a start and cancelling a started child.

For [#575](https://github.com/cohesivesystems/cohesive/issues/575), combine these pieces
in a carrier application. Keep two checks active through a document update. Race the
review deadline with a decision, then withdraw while a check completes. After restart,
verify which child closed, which effects need reconciliation and why a late update
cannot start new work. This requires the ownership and handler policies in
[#572](https://github.com/cohesivesystems/cohesive/issues/572) and
[#573](https://github.com/cohesivesystems/cohesive/issues/573).

This matrix describes the tested subset. It makes no claim of BPMN import or full conformance.

## Run

```sh
dotnet test src/Cohesive.Tests -c Release --filter 'FullyQualifiedName~FulfillmentRecoveryTests|FullyQualifiedName~FulfillmentRequiresRecoveryGuaranteesAtAdmission'
bash eng/test-durable-task-integration.sh
```

The first command skips scheduler cases without a connection string. The second
runs the scheduler suites using Docker or an existing dedicated test hub.
