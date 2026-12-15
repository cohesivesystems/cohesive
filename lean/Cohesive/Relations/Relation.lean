import Cohesive.Model.Core

namespace Cohesive

/-- A shape-indexed row of field definitions. The field language determines
whether each slot is an expression or a correlated collection. -/
inductive Projection (field : Contract → Type) : Shape → Type where
  | nil : Projection field .nil
  | cons : field k → Projection field tail → Projection field (.field name k tail)

def Projection.build (interpret : ∀ {k}, field k → Value k) :
    Projection field s → Record s
  | .nil => ()
  | .cons a rest => (interpret a, rest.build interpret)

/-- A typed projection builds one result row from two bindings. -/
abbrev Project (l r : Shape) := Projection (Expr l r)

namespace Project
export Projection (nil cons)
end Project

def Project.eval (x : Record l) (y : Record r) (p : Project l r s) : Record s :=
  p.build (fun a => a.eval x y)

@[simp] theorem Project.eval_nil (x : Record l) (y : Record r) :
    Project.eval x y .nil = () := rfl

@[simp] theorem Project.eval_cons (x : Record l) (y : Record r) (a : Expr l r k)
    (rest : Project l r s) :
    Project.eval x y (.cons (name := n) a rest) = (a.eval x y, rest.eval x y) := rfl

/-- Positive relational algebra over a snapshot, optionally with one recursive
predicate in scope. A closed query cannot read recursive facts. -/
inductive Query (db : Shape) : Shape → (ctx : Option Shape := none) → Type where
  | scan : Query db db ctx
  | facts : Query db s (some s)
  | closed : Query db s → Query db s (some f)
  | select : Query db l ctx → Expr l .nil flag → Project l .nil s → Query db s ctx
  | join : Query db l ctx → Query db r ctx → Expr l r flag → Project l r s → Query db s ctx

def Query.evalWith (rows : List (Record db)) :
    Query db s ctx → List (Record (ctx.getD .nil)) → List (Record s)
  | .scan, _ => rows
  | .facts, xs => xs
  | .closed q, _ => q.evalWith rows []
  | .select q p v, xs => ((q.evalWith rows xs).filter fun x => p.eval x ()).map fun x => v.eval x ()
  | .join a b p v, xs => (a.evalWith rows xs).flatMap fun x =>
      ((b.evalWith rows xs).filter fun y => p.eval x y).map fun y => v.eval x y

def Query.eval (rows : List (Record db)) (q : Query db s) := q.evalWith rows []

/-- Both input relations grow monotonically under membership observations. -/
theorem Query.monotoneWith (q : Query db s ctx) {xs ys : List (Record db)} (h : xs ⊆ ys)
    {a b : List (Record (ctx.getD .nil))} (hab : a ⊆ b) :
    q.evalWith xs a ⊆ q.evalWith ys b := by
  induction q with
  | scan => exact h
  | facts => exact hab
  | closed q ih => exact ih (a := []) (b := []) (fun _ hx => hx)
  | select q p v ih =>
    intro z hz
    simp only [evalWith, List.mem_map, List.mem_filter] at hz ⊢
    obtain ⟨x, ⟨hx, hp⟩, rfl⟩ := hz
    exact ⟨x, ⟨ih hab hx, hp⟩, rfl⟩
  | join a b p v ia ib =>
    intro z hz
    simp only [evalWith, List.mem_flatMap, List.mem_map, List.mem_filter] at hz ⊢
    obtain ⟨x, hx, y, ⟨hy, hp⟩, rfl⟩ := hz
    exact ⟨x, ia hab hx, y, ⟨ib hab hy, hp⟩, rfl⟩

theorem Query.monotone (q : Query db s) {xs ys : List (Record db)} (h : xs ⊆ ys) :
    q.eval xs ⊆ q.eval ys := q.monotoneWith h (fun _ hx => hx)

end Cohesive
