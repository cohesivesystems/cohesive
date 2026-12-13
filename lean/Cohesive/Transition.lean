import Cohesive.Core

namespace Cohesive

/-- Every branch has a terminal return by construction. -/
inductive Body (s c : Schema) (event result : Scalar) where
  | set : Field s k → Expr s c k → Body s c event result → Body s c event result
  | emit : Expr s c event → Body s c event result → Body s c event result
  | branch : Expr s c .flag → Body s c event result → Body s c event result →
      Body s c event result
  | ret : Expr s c result → Body s c event result

structure Applied (s : Schema) (e o : Scalar) where
  after : Row s
  emissions : List e.Val
  outcome : o.Val

/-- Expressions see the original bindings. Ordered writes update a private candidate. -/
def Body.run (before : Row s) (cmd : Row c) :
    Body s c e o → Row s → Applied s e o
  | .set f v rest, acc => rest.run before cmd (f.write (v.eval before cmd) acc)
  | .emit v rest, acc =>
    let a := rest.run before cmd acc
    { a with emissions := v.eval before cmd :: a.emissions }
  | .branch p yes no, acc =>
    if p.eval before cmd then yes.run before cmd acc else no.run before cmd acc
  | .ret v, acc => ⟨acc, [], v.eval before cmd⟩

structure Transition (s c : Schema) (e o : Scalar) where
  guards : List (Expr s c .flag × Expr s c o)
  body : Body s c e o

def Transition.decide (t : Transition s c e o) (x : Row s) (y : Row c) :
    Except o.Val (Applied s e o) :=
  match t.guards.find? (fun g => !(g.1.eval x y)) with
  | some g => .error (g.2.eval x y)
  | none => .ok (t.body.run x y x)

theorem Transition.admitted (t : Transition s c e o) (x : Row s) (y : Row c) :
    (∃ a, t.decide x y = .ok a) ↔ ∀ g ∈ t.guards, g.1.eval x y = true := by
  unfold decide
  split
  next h =>
    have mem := List.mem_of_find?_eq_some h
    have bad := List.find?_some h
    simp only [Bool.not_eq_true'] at bad
    simp only [reduceCtorEq, exists_false, false_iff]
    intro all
    exact Bool.noConfusion ((all _ mem).symm.trans bad)
  next h =>
    simp [List.find?_eq_none] at h
    exact ⟨fun _ g hg => h g.1 g.2 hg, fun _ => ⟨_, rfl⟩⟩

end Cohesive
