import Cohesive

open Cohesive Cohesive.Examples

private def capped : Expr Run Start flag := .le (.left attempt) (.lit (-1))

-- The second write and branch must both read the original attempt.
open scoped Cohesive.TransitionSyntax in
private def replaceAttempt : Transition Run Start text text := transition {
  set Attempt := 10;
  if expr(capped) then {
    set Attempt := entity.Attempt + cmd.ExpectedAttempt;
    emit entity.Id;
    return "changed"
  } else {
    return "reset"
  }
}

private def failTest (reason : String) : IO α := throw (IO.userError reason)

def main : IO Unit := do
  let .counterexample before cmd after ← SMT.check startRun capped
    | failTest "expected StartRun boundary"
  unless attempt.read before == -1 && cmd.1 == -1 && attempt.read after == 0 do
    failTest "incorrect boundary model"
  -- Reify a projection as an object and read it under symbolic substitution.
  let wrapped : Project Run Start (shape { n : integer }) := .cons (.left attempt) .nil
  let wrappedCap : Expr Run Start flag := .le (.get .here wrapped.record) (.lit (-1))
  let .counterexample _ _ _ ← SMT.check startRun wrappedCap
    | failTest "projected object changed the invariant"
  let .unsat ← SMT.check startRun capped (.le (.right .here) (.lit (-2)))
    | failTest "stale attempts should be rejected"
  let .unsat ← SMT.check replaceAttempt capped (.le (.right .here) (.lit 0))
    | failTest "ordered writes or snapshot reads changed"
  let .counterexample _ delta _ ← SMT.check replaceAttempt capped
    | failTest "positive deltas can violate the cap"
  unless delta.1 > 0 do failTest "expected positive delta"
  let cityInv : Expr Driver (shape { destination : object Address }) flag :=
    .eq (.left driverCity) (.lit "台北\n\"(exit)")
  let .counterexample old dest new ← SMT.check moveCity cityInv
    | failTest "expected changed city"
  unless driverCity.read new == city.read dest.1 && driverCity.read old != driverCity.read new do
    failTest "nested text assignment"
  let copyCity : Transition Driver (shape { destination : object Address }) (object Address) text := { moveCity with
    body :=
      .set address (.right .here) (.set driverCity (.left driverCity) (.ret (.lit "done"))) }
  let .unsat ← SMT.check copyCity cityInv | failTest "nested overwrite"
  let .error _ := SMT.replay startRun capped (.lit true) (scheduled (-1)) (0, ())
    | failTest "replayed stale command"
  let .error _ := SMT.replay startRun capped (.lit true) (scheduled (-2)) (-2, ())
    | failTest "replayed safe command"
  let .error _ := SMT.replay startRun capped (.lit true) (scheduled 0) (0, ())
    | failTest "replayed invalid initial state"
  -- Scalar invariants still work on records carrying an opaque collection.
  let clear : Transition Fleet.Schedule .nil flag flag :=
    ⟨[], .set (.next (.next .here)) (.lit false) (.ret (.lit true))⟩
  let .counterexample x _ y ← SMT.check clear (.left (.next (.next .here)))
    | failTest "collection-bearing record"
  unless x.2.1 == y.2.1 do failTest "replay changed unrelated collection"
  IO.println "SMT checks and witness replay passed"
