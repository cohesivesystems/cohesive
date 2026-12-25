import Examples.Shared.Freight

/-! A compiler fixture for the single-request profile. Both policies run on
the same seed and use the same request. Native tests replay the decisions. -/
open Cohesive Cohesive.Portable Freight

private def sample (op : Transition Load Insert Outcome
    (publishes := [StopInserted]) (requests := [CalculateDistance])) : IO Lean.Json := do
  let program ← op.verified "west" Freight.invariant seed
  let group : EntityModule := entityModule Load {
    invariant := Freight.invariant, transitions := [op.start, op.success.handler, op.failure.handler]
  }
  let cmd : Record Insert := ("OLM", 1, ())
  let approved ← IO.ofExcept ((op.start.action.decide seed cmd).mapError fun _ => "expected admission")
  let current := if op.settlement == .deferred then approved.after else seed
  let success := (group.model op.success.handler .atomicEntity).fixture current
    (op.success.arguments.eval cmd (270000, ()))
  let failure := (group.model op.failure.handler .atomicEntity).fixture current
    (op.failure.arguments.eval cmd ("closed", ()))
  return Lean.Json.mkObj [
    ("program", program),
    ("start", (group.model op.start .atomicEntity).fixture seed cmd),
    ("payload", encode CalculateDistance.input (op.payload.eval seed cmd)),
    ("success", success), ("failure", failure)]

#eval do
  IO.println (Lean.Json.mkObj [("deferred", ← sample insertStop), ("inline", ← sample insertMeasured)]).compress
