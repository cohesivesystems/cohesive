import Examples.Shared.Freight

open Cohesive Cohesive.Portable Freight
open scoped Cohesive.TransitionSyntax Cohesive.ExpressionSyntax

namespace FreightProofs

-- Both handlers retain the originating revision. Neither can accept the
-- carrier's attempt to choose a different load or a later revision.
example (stop : String) (v meters : Int) :
    insertStop.success.arguments.eval (stop, v, ()) (meters, ()) = (v, meters, ()) := rfl

example (stop reason : String) (v : Int) :
    insertStop.failure.arguments.eval (stop, v, ()) (reason, ()) = (v, reason, ()) := rfl

-- A late success cannot change the price of a new route.
example (v meters : Int) (hne : v ≠ 2) :
    insertStop.success.resume
      ("L1", "west", "SEA", "PDX", "TAC", 2, true, 0, 0, "", ())
      ("OLM", v, ()) (meters, ()) = .ok (.error (Outcome.member "superseded")) := by
  change (Except.ok (applyDistance.action.decide
    ("L1", "west", "SEA", "PDX", "TAC", 2, true, 0, 0, "", ()) (v, meters, ())) : Except String _) =
    .ok (.error (Outcome.member "superseded"))
  simp [applyDistance, Portable.Transition.define, Transition.decide, Expr.eval, Path.read,
    Scalar.equal, Ne.symm hne]

example : insertMeasured.failure.resume seed ("OLM", 1, ()) ("closed", ()) =
    .ok (.error (Outcome.member "failed")) := rfl

-- A request must have a declared channel and correctly typed mappings.
example : True := by
  fail_if_success
    let _ : Transition Load Insert Outcome :=
      transition "test/undeclared" 1 fun load cmd => do
        let answer ← request CalculateDistance {
          origin := load.origin, middle := cmd.stop, destination := load.destination
        } else .failed
        set meters := answer.meters
        return .inserted
  fail_if_success
    let _ : Transition Load Insert Outcome (requests := [CalculateDistance]) :=
      transition "test/wrong" 1 fun load cmd => do
        request CalculateDistance {
          origin := load.origin, middle := cmd.stop, destination := load.destination
        } reply to applyDistance {
          routeRevision := cmd.routeRevision, meters := reply.missing
        } on failure distanceFailed {
          routeRevision := cmd.routeRevision, reason := error.reason
        }
        return .inserted
  fail_if_success
    let _ : Transition Load Insert Outcome (publishes := [StopInserted]) :=
      transition "test/wrong-kind" 1 fun load cmd => do
        publish CalculateDistance {
          origin := load.origin, middle := cmd.stop, destination := load.destination
        }
        return .inserted
  fail_if_success
    let _ : Transition Load Insert Outcome (requests := [CalculateDistance]) :=
      transition "test/wrong-payload" 1 fun load cmd => do
        let answer ← request CalculateDistance {
          origin := load.origin, middle := cmd.routeRevision, destination := load.destination
        } else .failed
        set meters := answer.meters
        return .inserted
  trivial

end FreightProofs
