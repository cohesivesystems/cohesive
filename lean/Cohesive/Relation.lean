import Cohesive.Core

namespace Cohesive

/-- A typed projection builds one result row from two bindings. -/
inductive Project (l r : Shape) : Shape → Type where
  | nil : Project l r .nil
  | cons : Expr l r k → Project l r tail → Project l r (.field name k tail)

def Project.eval (x : Record l) (y : Record r) : Project l r s → Record s
  | .nil => ()
  | .cons a rest => (a.eval x y, rest.eval x y)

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
