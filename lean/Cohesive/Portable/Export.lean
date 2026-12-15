import Cohesive.Portable.Lower
import Cohesive.Verification.SMT

namespace Cohesive.Portable
open Lean (Json toJson)

private def noCommand : Path .nil k → Expr s c k
  | .down p _ => False.elim (emptyPath p)
where
  emptyPath : ∀ {t}, Path .nil t → False
    | _, .down p _ => emptyPath p

/-- After lowering checks the seeds, verify command feasibility, arithmetic safety and preservation of the state
invariant. The solver domain conservatively omits length and count rules. A witness
outside those rules leaves verification pending.

Lowering failures, counterexamples and inconclusive checks raise an IO error.
Rust trusts the producer assertion attached after this check. -/
def TransitionModel.verifyObligations (app : TransitionModel s c e o) : IO Unit := do
  let inv : Expr s.shape c.shape flag := Expr.subst (c := .nil) .snapshot .left noCommand app.invariant
  let stateDomain : Expr s.shape c.shape flag :=
    Expr.subst (.lit ()) noCommand .left ({} : InputContract s).domain
  let inv := if s.fields.isEmpty then inv else Expr.both inv stateDomain
  let domain : Expr s.shape c.shape flag := Expr.subst (.lit ()) noCommand .right app.input.domain
  unless app.input.effectiveRules.isEmpty do
    unless ← SMT.satisfiable (.both (Arithmetic.inputs .nil c.shape) app.input.domain) do
      throw (IO.userError s!"{app.source}: unsatisfiable input predicates")
  let domain := Expr.both (Arithmetic.inputs s.shape c.shape) domain
  if let some safe := Arithmetic.safety app.action then
    let overflow := Expr.both domain (.both inv (.eq safe (.lit false)))
    if let some (x, y) ← SMT.witness overflow then
      let witness := Json.mkObj [("before", encode s.shape x), ("command", encode c.shape y)]
      throw (IO.userError s!"{app.source}: possible signed 64-bit overflow {witness.compress}")
  match ← SMT.check app.action inv domain with
  | .unknown => throw (IO.userError s!"{app.source}: verification pending (Z3 unknown)")
  | .counterexample x y _ =>
    unless (app.input.violations y).isEmpty do
      throw (IO.userError s!"{app.source}: verification pending (witness outside size constraints)")
    throw (IO.userError s!"{app.source}: invariant counterexample {(app.fixture x y).compress}")
  | .unsat => pure ()

/-- Current producer assertion, emitted only after the source obligations succeed. -/
def Wire.verification : String × Json := ("verification", .str "z3-unsat")

/-- Lower and verify once. Keep the shared state separate and attach solver
evidence exclusively to the operation whose source was checked. -/
def TransitionModel.verifiedParts (app : TransitionModel s c e o) :
    IO (List (String × Json) × List (String × Json)) := do
  let (state, operation) ← IO.ofExcept (app.lowerParts.mapError fun e => s!"{app.source}: {e}")
  app.verifyObligations
  return (state, Wire.verification :: operation)

/-- Verify a linked operation without supplying a route or response table. -/
def TransitionModel.verifiedModel (app : TransitionModel s c e o) : IO Json := do
  let (state, operation) ← app.verifiedParts
  return Json.mkObj (state ++ operation)

end Cohesive.Portable
