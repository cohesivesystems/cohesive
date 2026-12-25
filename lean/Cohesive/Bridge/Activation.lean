import Cohesive.Transitions.Wp

namespace Cohesive.Activation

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

end Cohesive.Activation
