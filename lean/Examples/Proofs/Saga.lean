import Examples.Saga

/-! Executable reference checks for the exact deployment served by the Rust tests.
A private command trace models provisional state. Only successful blocks survive. -/
namespace SagaTests
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.WorkflowSyntax

private def trace (refused : List String) (existing := false) :=
  (sagaFulfill.runAtomic "local" ("closed", "A", 3, ()) ([] : List String) fun
    | .existsRow q _ => do
      return q.id != byId.id || existing || (← get).contains recordLine.id
    | .call op _ _ => do
      modify (· ++ [op.id])
      return !refused.contains op.id).toOption.map fun (exit, calls) => (exit.outcome.wire, calls)

#guard trace [] == some ("ReservedAndSubmitted", [takeStock.id, recordLine.id, submit.id])
#guard trace [takeStock.id] == some ("InsufficientStock", [])
#guard trace [] true == some ("ReservationConflict", [takeStock.id, putBack.id])
#guard trace [submit.id] == some ("OrderRejected",
  [takeStock.id, recordLine.id, releaseLine.id, putBack.id])
#guard trace [submit.id, releaseLine.id] == some ("ExecutionFailed",
  [takeStock.id, recordLine.id])
#guard trace [submit.id, putBack.id] == some ("ExecutionFailed",
  [takeStock.id, recordLine.id, releaseLine.id])

#guard sagaFulfill.durability == .required
#guard sagaService.lower.toOption.any fun model =>
  model.requirements.contains .«saga-compensation» &&
  model.requirements.contains .«atomic-workflows» && model.requirements.contains .«durable-workflows»
#guard (realize sagaService localInfra).assurance.toOption.isNone
#guard (realize sagaService sagaInfra).assurance.isOk
#guard ({sagaFulfill with durability := .optional} : Workflow Request Outcome).checkScopes.isOk == false
#guard (Workflow.atomic .snapshot sagaFulfill).checkScopes.isOk == false

private def invalid : Workflow Request Outcome :=
  workflow "test/invalid" 1 fun input => do
    saga do
      atomic .snapshot do
        require call takeStock(input.sku) {quantity := input.quantity} else .insufficient
      compensate do
        require call putBack(input.sku) {quantity := input.quantity} else abort .failed
      return .reserved

#guard !invalid.checkScopes.isOk

private def withdraw : Workflow Request Outcome :=
  workflow "test/withdraw" 1 fun input => do
    saga do
      atomic .snapshot do
        require call takeStock(input.sku) {quantity := input.quantity} else abort .insufficient
      compensate do
        require call putBack(input.sku) {quantity := input.quantity} else abort .failed
      abort .rejected

#guard (withdraw.runAtomic "local" ("A", "B", 1, ()) ([] : List String) fun
  | .call op _ _ => do modify (· ++ [op.id]); return true
  | _ => pure true).toOption.any fun (exit, calls) =>
    exit.outcome.id == "rejected" && calls == [takeStock.id, putBack.id]

end SagaTests
