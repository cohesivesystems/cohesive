import Cohesive.Transition
namespace Cohesive

/-- Propagate an applied-result postcondition, keeping snapshot reads separate from writes. -/
def Body.wp (x : Record s) (cmd : Record c) :
    Body s c e o → Record s → (Applied s e o → Prop) → Prop
  | .ret v, acc, Q => Q ⟨acc, [], v.eval x cmd⟩
  | .set f v next, acc, Q => next.wp x cmd (f.write (v.eval x cmd) acc) Q
  | .emit v next, acc, Q =>
      next.wp x cmd acc fun a => Q {a with emissions := v.eval x cmd :: a.emissions}
  | .branch p yes no, acc, Q =>
      if p.eval x cmd then yes.wp x cmd acc Q else no.wp x cmd acc Q

theorem Body.wp_exact (x : Record s) (cmd : Record c) (b : Body s c e o)
    (acc : Record s) (Q : Applied s e o → Prop) :
    b.wp x cmd acc Q ↔ Q (b.run x cmd acc) := by
  induction b generalizing acc Q with
  | ret => rfl
  | set f v next ih => exact ih _ _
  | emit v next ih => exact ih acc (fun a => Q {a with emissions := v.eval x cmd :: a.emissions})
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
  | here : Direct (.here (name := name) (k := k) (rest := tail))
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

namespace Activation

/-- Policy for a designated flag and count. -/
def safe (p : Path s flag) (q : Path s integer) (x : Record s) :=
  p.read x = true → q.read x = 0

/-- Reify the body WP as a normal pre-state expression. -/
inductive Condition where
  | always
  | countEqualsZero

def condition (v : Bool) : Condition := if v then .countEqualsZero else .always

def Condition.expr (q : Path s integer) : Condition → Expr s .nil flag
  | .always => .lit true
  | .countEqualsZero => .eq (.left q) (.lit 0)

def body (p : Path s flag) (v result : Bool) : Body s .nil flag flag :=
  .set p (.lit v) (.ret (.lit result))

theorem exact_condition {p : Path s flag} {q : Path s integer}
    (hp : Direct p) (hq : Direct q) (v result : Bool) (x : Record s) :
    ((condition v).expr q).eval x () = true ↔
      (body p v result).wp x () x (fun a => safe p q a.after) := by
  rw [Body.wp_exact]
  simp only [body, Body.run, Expr.eval, safe, Path.read_write, untouched hp hq]
  cases v <;> simp [condition, Condition.expr, Expr.eval, Scalar.equal]

end Activation
end Cohesive
