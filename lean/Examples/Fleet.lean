import Cohesive.Portable

open Cohesive Cohesive.Portable
open scoped Cohesive.TransitionSyntax Cohesive.Schema

abbrev BlockerCount : Refinement where
  id := "fleet/blockers"
  revision := 1
  code := "blockers.int32"
  message := "Use a signed 32-bit blocker count."
  bounds := .range Int32.minValue.toInt Int32.maxValue.toInt

def Driver := schema { Active : flag, RemainingBlockers : BlockerCount, Label : text }
def ActivateDriver := schema { ExpectedBlockers : BlockerCount }

def safe : Expr Driver.shape .nil flag :=
  .choose (transitionExpr% entity.Active) (transitionExpr% entity.RemainingBlockers == 0) (.lit true)

-- Kernel-checked meaning of the property. Inductiveness is checked separately on every export.
theorem safe_iff (active : Bool) (n : Int) (label : String) :
    safe.eval (active, n, label, ()) () = true ↔ (active = true → n = 0) := by
  cases active <;> simp [safe, Expr.eval, Path.read, Scalar.equal]

def fleet : SingleOperation Driver ActivateDriver where
  entity := "Driver"
  operation := "ActivateDriver"
  source := location%
  action := transition {
    require entity.RemainingBlockers == cmd.ExpectedBlockers else "stale";
    require entity.RemainingBlockers == 0 else "blocked";
    if entity.Active then {
      return "already-active"
    } else {
      set Active := true;
      set Label := "active";
      emit entity.Label;
      emit "activated";
      return "ok"
    }
  }
  invariant := safe
  post := ⟨"/drivers/{id}/activate",
    [("stale", 409), ("blocked", 422), ("already-active", 200), ("ok", 200)]⟩
  repository := .atomicEntity
  seeds := [("ready", (false, 0, "pending", ())), ("blocked", (false, 1, "pending", ()))]

def main (args : List String) : IO Unit := do
  if args == ["check"] then
    let commands : List (Record ActivateDriver.shape) := [(-1, ()), (0, ()), (1, ())]
    for (id, seed) in fleet.seeds do
      if let some trace := fleet.counterexample commands 4 seed then
        throw (IO.userError s!"{id}: {(Lean.toJson (trace.map (encode ActivateDriver.shape))).compress}")
    IO.println "bounded check passed (seeded states, depth 4, expected blockers -1/0/1)"
  else if args == ["fixtures"] then
    for active in [false, true] do
      for n in [-1, 0, 1] do
        for expected in [-1, 0, 1] do
          let x : Record Driver.shape := (active, n, "pending", ())
          if safe.eval x () then
            IO.println (fixture fleet x (expected, ())).compress
  else
    exportVerified fleet
