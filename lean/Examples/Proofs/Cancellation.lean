import Examples.CancellablePacking

open Cohesive Fulfillment

/-- Releasing a confirmed occurrence preserves the other units on this
order and clears the owner exactly when the slot becomes empty. -/
theorem unpack_exact (sku part order : String) (other units : Int)
    (remaining : 0 ≤ other) :
    unpack.action.decide (sku, part, order, other + units, ()) (order, units, ()) =
      .ok ⟨(sku, part, if other = 0 then "" else order, other, ()), [],
           ReleaseResult.member "released"⟩ := by
  have enough : units ≤ other + units := by omega
  by_cases empty : other = 0
  · subst other
    simp [unpack, Portable.Transition.define, Transition.decide, Expr.eval, Path.read, Scalar.equal,
      List.find?, Body.run, Path.write]
  · simp [unpack, Portable.Transition.define, Transition.decide, Expr.eval, Path.read, Scalar.equal, enough,
      List.find?, Body.run, Path.write, empty, show other + units ≠ units by omega]

/-- A stale cleanup cannot release a different order's assignment. -/
theorem unpack_wrong_owner (sku part owner order : String) (held units : Int)
    (different : owner ≠ order) :
    unpack.action.decide (sku, part, owner, held, ()) (order, units, ()) =
      .error (ReleaseResult.member "conflict") := by
  simp [unpack, Portable.Transition.define, Transition.decide, Expr.eval, Path.read, Scalar.equal, different]
