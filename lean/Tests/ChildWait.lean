import Examples.DurablePacking

open Cohesive Cohesive.Portable Cohesive.Portable.IR.Process Fulfillment Lean

-- Start after a successful reservation. Resolve every successor from the
-- child declaration so the test never hard-codes a generated label.
private def deadline (path : ValuePath) : Except String Int :=
  match path.fields with
  | ["opensAt"] => pure 10
  | ["dueAt"] => pure 20
  | _ => throw "unknown deadline"

private def decideScan (observation : WaitObservation) : Except String Json := do
  let .perform _ (.effect cut) _ := confirmReservation.body | throw "missing reservation"
  let some start ← cut.resumeWait deadline none .activate | throw "expected a checkpoint"
  let some (.effect timer) := confirmReservation.continuations.lookup start.target | throw "missing timer"
  unless (← timer.resumeWait deadline none (.clock 9)).isNone do throw "early clock accepted"
  let some ready ← timer.resumeWait deadline none (.clock 10) | throw "expected a timer"
  let some (.effect wait) := confirmReservation.continuations.lookup ready.target | throw "missing signal"
  let some edge ← wait.resumeWait deadline (some 10) observation | return .null
  match confirmReservation.continuations.lookup edge.target with
  | some (.done result) => return Json.mkObj [("outcome", .str result.wire), ("failed", .bool false)]
  | some (.fail result) => return Json.mkObj [("outcome", .str result.wire), ("failed", .bool true)]
  | _ => throw "expected a terminal scan decision"

#eval do
  for atMs in [9, 10, 19, 20, 21] do
    for (name, observation) in [("clock", WaitObservation.clock atMs), ("scan", .delivered scanned atMs)] do
      let result ← IO.ofExcept (decideScan observation)
      IO.println (Json.mkObj [("kind", .str name), ("at", toJson atMs), ("result", result)]).compress
