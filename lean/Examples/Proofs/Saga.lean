import Examples.MixedSaga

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

-- Every branch, including a correction that never runs on success, must
-- have one transactional owner. Both models are valid on PostgreSQL.
private def result := enum "test/result" 1 { failed => "Failed", done => "Done" }

private def guardedReverse : Workflow Request result :=
  workflow "test/guarded-reverse" 1 fun input => do
    saga do
      atomic .snapshot do
        require call takeStock(input.sku) {quantity := input.quantity} else abort .failed
      compensate do
        require exists orderSummary(input.orderId) else abort .failed
        require call putBack(input.sku) {quantity := input.quantity} else abort .failed
      return .done

private def scannedBlock : Workflow Key result :=
  workflow "test/scanned-block" 1 fun input => do
    atomic .serializable do
      require exists details { orderId := input.orderId } else abort .failed
      require call submit(input.orderId) {} else abort .failed
    return .done

private def placementRejected {s : Schema} (w : Workflow s result) (reason : String) : Bool :=
  let app := {service with workflows := [w], apis := [entityApi, viewApi]}
  app.lower.isOk && (realize app sagaInfra).assurance.isOk &&
    match (realize app mixedSaga.infrastructure).assurance with
    | .error message => message.contains reason
    | .ok _ => false

#guard placementRejected guardedReverse "one command"
#guard placementRejected scannedBlock "independent scan"

end SagaTests
