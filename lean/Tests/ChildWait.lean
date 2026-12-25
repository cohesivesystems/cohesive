import Examples.DurablePacking

open Cohesive Cohesive.Portable Cohesive.Portable.IR.Process Fulfillment Lean

-- Start after a successful reservation. Resolve every successor from the
-- child declaration so the test never hard-codes a generated label.
private def deadline (path : ValuePath) : Except String Int :=
  match path.fields with
  | ["opensAt"] => pure 10
  | ["dueAt"] => pure 20
  | _ => throw "unknown deadline"

private def scanWait (previous : Int) : Except String Effect := do
  let .perform _ (.effect cut) _ := confirmReservation.body | throw "missing reservation"
  let some start ← cut.resumeWait deadline none .activate | throw "expected a checkpoint"
  let some (.effect timer) := confirmReservation.continuations.lookup start.target | throw "missing timer"
  unless (← timer.resumeWait deadline none (.clock 9)).isNone do throw "early clock accepted"
  let some ready ← timer.resumeWait deadline none (.clock previous) | throw "expected a timer"
  let some (.effect wait) := confirmReservation.continuations.lookup ready.target | throw "missing signal"
  return wait

private def decideScan (wait : Effect) (previous : Int) (observation : WaitObservation) :
    Except String Json := do
  let some edge ← wait.resumeWait deadline (some previous) observation | return .null
  match confirmReservation.continuations.lookup edge.target with
  | some (.done result) => return Json.mkObj [("outcome", .str result.wire), ("failed", .bool false)]
  | some (.fail result) => return Json.mkObj [("outcome", .str result.wire), ("failed", .bool true)]
  | _ => throw "expected a terminal scan decision"

-- A tie between clause priorities is outside the supported profile.
-- A scan and a clock at the same instant are both tested below.
private def checkPriority : Except String Unit := do
  let .awaitMatch [notice, timeout] policy ← scanWait 10 | throw "missing signal"
  let tied := Effect.awaitMatch [{notice with priority := timeout.priority}, timeout] policy
  if let .ok _ := tied.resumeWait deadline none (.delivered scanned 20) then
    throw "accepted tied signal priority"

#eval do
  IO.ofExcept checkPriority
  for previous in [10, 20, 21] do
    let wait ← IO.ofExcept (scanWait previous)
    for atMs in [9, 10, 19, 20, 21, 22] do
      for (name, observation) in [
          ("clock", WaitObservation.clock atMs), ("scan", .delivered scanned atMs),
          ("wrongRevision", .delivered { scanned with revision := 2 } atMs)] do
        let result ← IO.ofExcept (decideScan wait previous observation)
        IO.println (Json.mkObj [("previous", toJson previous), ("kind", .str name),
          ("at", toJson atMs), ("result", result)]).compress
