import Cohesive.Portable.Lower
import Cohesive.Verification.SMT

namespace Cohesive.Portable
open Lean (Json toJson)

private def noCommand : Path .nil k → Expr s c k
  | .down p _ => False.elim (emptyPath p)
where
  emptyPath : ∀ {t}, Path .nil t → False
    | _, .down p _ => emptyPath p

/-- Check seeds, command feasibility, arithmetic safety and preservation of the state
invariant. The solver domain conservatively omits length and count rules. A witness
outside those rules leaves verification pending.

On success, return the model with its `z3-unsat` marker. Lowering
failures, counterexamples and inconclusive checks raise an IO error. Rust trusts this
producer assertion. It neither reruns Z3 nor checks a Lean proof certificate. -/
private def verify (app : TransitionModel s c e o) (encoded : Except String Json) : IO Json := do
  let model ← IO.ofExcept (encoded.mapError fun e => s!"{app.source}: {e}")
  let inv : Expr s.shape c.shape flag := Expr.subst (c := .nil) .snapshot .left noCommand app.invariant
  let stateDomain : Expr s.shape c.shape flag :=
    Expr.subst (.lit ()) noCommand .left ({} : InputContract s).domain
  let inv := if s.fields.isEmpty then inv else Expr.both inv stateDomain
  for (id, x) in app.seeds.map app.entity.seed do
    unless app.safe x do
      throw (IO.userError s!"{app.source}: initial invariant failed for {id}")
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
  | .unsat => return model.setObjVal! "verification" (.str "z3-unsat")

/-- Verify a linked operation without supplying a route or response table. -/
def TransitionModel.verifiedModel (app : TransitionModel s c e o) : IO Json :=
  verify app app.lower

/-- Verify the standalone HTTP profile, including its route and response table. -/
def verifiedModel (app : SingleOperation s c e o) : IO Json :=
  verify app.toTransitionModel (lower app)

/-- Export a standalone operation for the original single-plan host. -/
def exportVerified (app : SingleOperation s c e o) : IO Unit := do
  IO.println (← verifiedModel app).compress

end Cohesive.Portable
