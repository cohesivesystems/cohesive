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
private def run (remaining cancelled count : Nat) (acceptCredit := true) :=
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
  (cancelRemainder.runAtomic "local" ("legacy", ()) [] step read).toOption.map fun (exit, trace) =>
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

end Remainder.Tests
