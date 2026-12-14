import Cohesive.Portable

open Cohesive
open scoped Cohesive.TransitionSyntax

/-- error: duplicate enum case 'new' -/
#guard_msgs in
example := enum "bad" 1 { new, new => "other" }

/-- error: duplicate enum wire value 'new' -/
#guard_msgs in
example := enum "bad" 1 { new, old => "new" }

def Phase := enum "sample/phase" 1 { first => "A", last => "B" }
def Row := shape { phase : enumeration Phase }
def Other := enum "sample/other" 1 { first => "A", last => "B" }

example : True := by
  fail_if_success
    let _ : Expr Row Row flag := transitionExpr% entity.phase == .missing
  fail_if_success
    let _ : Expr Row (shape { phase : enumeration Other }) flag :=
      transitionExpr% entity.phase == cmd.phase
  trivial

def Nested := shape { current : object Row, history : collection Row }

example (r : Record Nested) : decode Nested (encode Nested r) = .ok r :=
  decode_encode Nested r (by simp [Nested, Row, Shape.WellFormed, Shape.names, enumeration])

example : (Phase.member "first").wire = "A" := rfl
example : (Phase.member "last").id = "last" := rfl
example : Phase.decode "first" = .error "sample/phase@1: unknown enum value 'first'" := rfl

-- The first query is satisfiable only if an invalid third case could be assigned.
def onlyIfUnknown : Transition Row Row text text := transition {
  require (cmd.phase == .first) == false else "first";
  require (cmd.phase == .last) == false else "last";
  set phase := .last;
  return "changed"
}

def main : IO Unit := do
  let inv : Expr Row Row flag := transitionExpr% entity.phase == .first
  let .unsat ← SMT.check onlyIfUnknown inv
    | throw (IO.userError "enum domain was not bounded")
  let unsafeChange := { onlyIfUnknown with guards := onlyIfUnknown.guards.take 1 }
  let .counterexample x y z ← SMT.check unsafeChange inv
    | throw (IO.userError "expected replayable enum model")
  unless x.1.id == "first" && y.1.id == "last" && z.1.id == "last" do
    throw (IO.userError "wrong enum witness")
  IO.println "Enum model and witness checks passed"
