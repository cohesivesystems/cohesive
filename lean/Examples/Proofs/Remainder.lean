import Examples.Remainder

/-! Evaluate the same typed lookups and workflow as the PostgreSQL fixture.
The trace is provisional state, so an abort must discard both commands. -/
namespace Remainder.Tests
open Cohesive Cohesive.Portable

#guard service.checkLinks.isOk
#guard service.lower.toOption.any (·.requirements.contains .«http-transaction»)
private def responses : ClosedResponses Outcome :=
  respond { ok => 200, missing => 404, conflict => 409 }
#guard !(cancelRemainder.checkTransaction .get responses).isOk
#guard !(({cancelRemainder with atomicIsolation? := none} : Workflow Benchmark.Key Outcome)
  |>.checkTransaction .post responses).isOk
#guard !(cancelRemainder.checkTransaction .post
  (respond { ok => 200, missing => 404, conflict => 200 })).isOk
#guard !(cancelRemainder.checkTransaction .post
  (respond { ok => 409, missing => 404, conflict => 409 })).isOk
open scoped Cohesive.WorkflowSyntax
-- The new method-first spelling erases to exactly the existing binding.
example : (Endpoint.post "ship" "/orders/{id}/ship" (.action ship .json summary)
    (respond { applied => 200, conflict => 409 })) =
    .action "ship" "/orders/{id}/ship" ship .json
      (respond { applied => 200, conflict => 409 }) summary .code := rfl
example : (Endpoint.post "cancel" "/orders/{id}/cancel-remainder"
    (.transaction cancelRemainder balance) responses) =
    .transaction "cancel" .post "/orders/{id}/cancel-remainder" cancelRemainder responses balance := rfl

example : True := by
  fail_if_success
    let _ := Endpoint.get "ship" "/orders/{id}/ship" (.action ship .json summary)
      (respond { applied => 200, conflict => 409 })
  fail_if_success
    let _ := Endpoint.post "ship" "/orders/{id}/ship" (.action ship .json summary)
  trivial

-- Branch order and notation do not change the control flow.
private def both : Workflow Benchmark.Key Outcome :=
  workflow "test/both" 1 fun input => do
    let rows ← fetch reservations { orderId := input.orderId }
    let line ← require one rows else
      | .many => return .conflict
      | .empty => return .conflict
    return .ok

private def short : Workflow Benchmark.Key Outcome :=
  workflow "test/both" 1 fun input => do
    let rows ← fetch reservations { orderId := input.orderId }
    let line ← require one rows else .conflict
    return .ok
example : both.body = short.body := rfl

example : True := by
  fail_if_success
    let _ : Workflow Benchmark.Key Outcome :=
      workflow "bad" 1 fun input => do
        let rows ← fetch reservations { orderId := input.orderId }
        let line ← require one rows else
          | .empty => return .missing
        return .ok
  fail_if_success
    let _ : Workflow Benchmark.Key Outcome :=
      workflow "bad" 1 fun input => do
        let rows ← fetch reservations { orderId := input.orderId }
        let line ← require one rows else
          | .many => return .conflict
          | .many => return .missing
        return .ok
  trivial

private def loop : Workflow Benchmark.Key Outcome :=
  Workflow.atomic .readCommitted <|
    workflow "orders/unbounded" 1 fun input => do
      let rows ← fetch reservations { orderId := input.orderId }
      for line in rows do
        require line.remaining == 0 else .conflict
      return .ok
#guard !loop.checkScopes.isOk

private def fixture (remaining cancelled count : Nat) : sources.Snapshot :=
  ⟨((List.range count).map fun i => (s!"line-{i}", "local", "legacy", "widget", 3, false, ()),
    [("legacy", "local", if cancelled == 0 then Status.member "packed" else Status.member "cancelled",
      cancelled == 0, remaining, min remaining 1, cancelled, ())], ())⟩

private abbrev Trace := List (String × String × Lean.Json)
private def run (remaining cancelled count : Nat) (acceptCredit := true)
    (process : Workflow Benchmark.Key Outcome := cancelRemainder) :=
  let data := fixture remaining cancelled count
  let read : Workflow.Reader (StateT Trace (Except String)) :=
    fun {db} {_ _} q partition args => do
      let rows ← ofExcept (decode db.snapshotShape (encode sources.snapshotShape data.rows))
      ofExcept ((q.plan.eval ⟨rows⟩ partition args).mapError (fun e => reprStr e))
  let step : Workflow.Step → StateT Trace (Except String) Bool
    | .existsRow _ key => pure (key.id == "legacy")
    | .call (cmd := c) op key payload => do
      modify (· ++ [(op.id, key.id, encode c.shape payload)])
      return op.id != Benchmark.putBack.id || acceptCredit
  (process.runAtomic "local" ("legacy", ()) [] step read).toOption.map fun (exit, trace) =>
    (exit.outcome.wire, exit.failed, trace)

#guard run 2 0 1 == some ("OK", false, [
  (cancel.id, "legacy", Lean.Json.mkObj [("quantity", .num 3)]),
  (Benchmark.putBack.id, "widget", Lean.Json.mkObj [("quantity", .num 2)])])
#guard run 2 0 1 false == some ("OrderRemainderNotCancellable", true, [])
#guard run 0 2 1 == some ("OK", false, [])
#guard [0, 2].all fun count =>
  run 2 0 count == some ("OrderRemainderNotCancellable", false, [])
#guard (balances.eval (fixture 0 2 1) "local" ("legacy", ())).toOption ==
  some [("legacy", Status.member "cancelled", 1, 2, 0, ())]

/-- Write before checking cardinality. Both mismatch paths must roll back
this provisional shipment and return distinct outcomes. -/
def probe : Workflow Benchmark.Key Outcome :=
  Workflow.atomic .readCommitted <|
    workflow "test/cardinality" 1 fun input => do
      require call ship(input.orderId) { quantity := 1 } else abort .conflict
      let rows ← fetch reservations { orderId := input.orderId }
      let line ← require one rows else
        | .many => do
          require exists summary(input.orderId) else abort .missing
          abort .conflict
        | .empty => abort .missing
      require 1 <= line.quantity else abort .conflict
      return .ok

def branchDeployment := { deployment with application := { service with
  workflows := [probe]
  apis := [{ endpoints := [
    .post "probe" "/orders/{id}/probe" (.transaction probe balance) responses ] }] } }

#guard branchDeployment.application.lower.toOption.any (·.requirements.contains .«cardinality-handlers»)
#guard !(service.lower.toOption.any (·.requirements.contains .«cardinality-handlers»))
#guard run 2 0 0 (process := probe) == some ("OrderMissing", true, [])
#guard run 2 0 2 (process := probe) == some ("OrderRemainderNotCancellable", true, [])
#guard run 2 0 1 (process := probe) == some ("OK", false,
  [(ship.id, "legacy", Lean.Json.mkObj [("quantity", .num 1)])])

end Remainder.Tests
