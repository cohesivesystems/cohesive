import Cohesive.Core

namespace Cohesive

/-- A typed projection builds one result row from two bindings. -/
inductive Project (l r : Shape) : Shape → Type where
  | nil : Project l r .nil
  | cons : Expr l r k → Project l r tail → Project l r (.field name k tail)

def Project.eval (x : Record l) (y : Record r) : Project l r s → Record s
  | .nil => ()
  | .cons a rest => (a.eval x y, rest.eval x y)

/-- Positive relational algebra over a snapshot of a single table. -/
inductive Query (db : Shape) : Shape → Type where
  | scan : Query db db
  | select : Query db l → Expr l .nil flag → Project l .nil s → Query db s
  | join : Query db l → Query db r → Expr l r flag → Project l r s → Query db s

def Query.eval (rows : List (Record db)) : Query db s → List (Record s)
  | .scan => rows
  | .select q p v => ((q.eval rows).filter fun x => p.eval x ()).map fun x => v.eval x ()
  | .join a b p v => (a.eval rows).flatMap fun x =>
      ((b.eval rows).filter fun y => p.eval x y).map fun y => v.eval x y

/-- Membership observations grow under insertions. This forgets multiplicity and order. -/
theorem Query.monotone (q : Query db s) {xs ys : List (Record db)} (h : xs ⊆ ys) :
    q.eval xs ⊆ q.eval ys := by
  induction q with
  | scan => exact h
  | select q p v ih =>
    intro z hz
    simp only [eval, List.mem_map, List.mem_filter] at hz ⊢
    obtain ⟨x, ⟨hx, hp⟩, rfl⟩ := hz
    exact ⟨x, ⟨ih hx, hp⟩, rfl⟩
  | join a b p v ia ib =>
    intro z hz
    simp only [eval, List.mem_flatMap, List.mem_map, List.mem_filter] at hz ⊢
    obtain ⟨x, hx, y, ⟨hy, hp⟩, rfl⟩ := hz
    exact ⟨x, ia hx, y, ⟨ib hy, hp⟩, rfl⟩

end Cohesive
