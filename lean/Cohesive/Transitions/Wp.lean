import Cohesive.Transitions.Transition
namespace Cohesive

/-- Propagate an applied-result postcondition, keeping snapshot reads separate from writes. -/
def Body.wp (x : Record s) (cmd : Record c) :
    Body s c e o → Record s → (Applied s e o → Prop) → Prop
  | .ret v, acc, Q => Q ⟨acc, [], v.eval x cmd⟩
  | .set f v next, acc, Q => next.wp x cmd (f.write (v.eval x cmd) acc) Q
  | .emit v next, acc, Q =>
      next.wp x cmd acc fun a => Q {a with emissions := Events.eval (e := e) x cmd v :: a.emissions}
  | .branch p yes no, acc, Q =>
      if p.eval x cmd then yes.wp x cmd acc Q else no.wp x cmd acc Q

/-- The computed precondition characterizes execution, including ordered emissions. -/
theorem Body.wp_exact (x : Record s) (cmd : Record c) (b : Body s c e o)
    (acc : Record s) (Q : Applied s e o → Prop) :
    b.wp x cmd acc Q ↔ Q (b.run x cmd acc) := by
  induction b generalizing acc Q with
  | ret => rfl
  | set f v next ih => exact ih _ _
  | emit v next ih => exact ih acc (fun a => Q {a with emissions := Events.eval (e := e) x cmd v :: a.emissions})
  | branch p yes no a b =>
    simp only [wp, run]
    split
    · exact a _ _
    · exact b _ _

/-- Among predicates that guarantee the postcondition, wp admits every safe input. -/
theorem Body.weakest (b : Body s c e o) (Q : Applied s e o → Prop)
    (guard : Record s → Record c → Prop) :
    (∀ x y, guard x y → Q (b.run x y x)) ↔
    (∀ x y, guard x y → b.wp x y x Q) := by
  simp only [wp_exact]

/-- A top-level field. This proof excludes descent through an enclosing object. -/
inductive Direct : Path s k → Prop where
  /-- Select the first top-level field. -/
  | here : Direct (.here (name := name) (k := k) (rest := tail))
  /-- Skip one top-level field without entering it. -/
  | next {p : Path tail k} : Direct p → Direct (.next (name := name) (h := h) p)

/-- An update to a direct Boolean field cannot change a direct integer field. -/
theorem untouched {p : Path s flag} {q : Path s integer}
    (hp : Direct p) (hq : Direct q) (v : Bool) (x : Record s) :
    q.read (p.write v x) = q.read x := by
  cases hp with
  | here => cases hq; rfl
  | next a =>
    cases hq with
    | here => rfl
    | next b => exact untouched a b v x.2
termination_by sizeOf s

end Cohesive
