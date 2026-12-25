import Cohesive.Syntax.Shape
import Cohesive.Syntax.Relation

namespace Cohesive.Examples
open scoped RelationSyntax

abbrev Edge := shape { src : integer, dst : integer }
def edges : Query Edge Edge := relation { scan }

/-- Nonempty paths. No reflexive edge is assumed. -/
def reachable : Datalog Edge Edge := datalog {
  seed edges;
  rule {
    from .facts join .scan on left.dst == right.src
    select { src := left.src, dst := right.dst }
  }
}

def chain : List (Record Edge) := [(1, 2, ()), (2, 3, ()), (3, 4, ())]

/-- A graph-theoretic reference independent of the rule evaluator. -/
inductive Walk (graph : List (Record Edge)) : Int → Int → Prop where
  | edge : (a, b, ()) ∈ graph → Walk graph a b
  | extend : Walk graph a b → (b, c, ()) ∈ graph → Walk graph a c

private theorem reach_step (g : List (Record Edge)) (known : Record Edge → Prop) (a c : Int) :
    reachable.step g known (a, c, ()) ↔
    (a, c, ()) ∈ g ∨ ∃ b, known (a, b, ()) ∧ (b, c, ()) ∈ g := by
  simp [Datalog.step, reachable, edges, Query.evalWith, List.mem_flatMap,
    List.mem_map, List.mem_filter, Expr.eval, Path.read, Scalar.equal]

  constructor
  · rintro (⟨_, h⟩ | ⟨xs, valid, _, b, ⟨_, hx⟩, ⟨_, hg⟩, rfl⟩)
    · exact .inl h
    · exact .inr ⟨b, valid _ _ _ hx, hg⟩
  · rintro (h | ⟨b, hx, hg⟩)
    · exact .inl ⟨⟨[], by simp⟩, h⟩
    · exact .inr ⟨[(a, b, ())], by simp_all, a, b, ⟨(), by simp⟩, ⟨(), hg⟩, rfl⟩

/-- The macro program derives exactly the nonempty paths on every graph. -/
theorem reachable_iff_walk (g : List (Record Edge)) (a b : Int) :
    reachable.lfp g (a, b, ()) ↔ Walk g a b := by
  constructor
  · intro h
    apply h (fun z => Walk g z.1 z.2.1)
    rintro ⟨x, y, _⟩ hz
    rcases (reach_step g _ x y).mp hz with e | ⟨_, path, e⟩
    · exact .edge e
    · exact .extend path e
  · intro path
    induction path with
    | edge h => exact reachable.closed g _ ((reach_step g _ _ _).mpr (.inl h))
    | extend _ h ih => exact reachable.closed g _ ((reach_step g _ _ _).mpr (.inr ⟨_, ih, h⟩))

/-- All path endpoints come from input edges, even in cyclic graphs. -/
theorem reachable_terminates (g : List (Record Edge)) :
    ∃ budget, (reachable.saturate g budget).isComplete = true := by
  apply reachable.terminates g (g.flatMap fun x => g.map fun y => (x.1, y.2.1, ()))
  rintro ⟨a, c, _⟩ hz
  rcases (reach_step g _ a c).mp hz with h | ⟨b, path, h⟩
  · exact List.mem_flatMap.mpr ⟨_, h, List.mem_map.mpr ⟨_, h, rfl⟩⟩
  · obtain ⟨x, hx, rest⟩ := List.mem_flatMap.mp path
    obtain ⟨y, _, eq⟩ := List.mem_map.mp rest
    cases eq
    exact List.mem_flatMap.mpr ⟨x, hx, List.mem_map.mpr ⟨_, h, rfl⟩⟩

-- A budget is not negative evidence. Direct facts can already be known.
#guard (reachable.saturate chain 1).lookup (1, 2, ()) == some true
#guard (reachable.saturate chain 1).lookup (1, 4, ()) == none
#guard (reachable.saturate chain 4).lookup (1, 4, ()) == some true
#guard (reachable.saturate chain 4).lookup (4, 1, ()) == some false
#guard (reachable.saturate chain 4).isComplete
#guard !(reachable.saturate chain 2).isComplete
#guard (reachable.saturate [] 1).isComplete
#guard match reachable.saturate [(1, 2, ()), (1, 2, ()), (2, 1, ())] 3 with
  | .complete xs _ => xs.length == 4 && xs.contains (1, 1, ()) && xs.contains (2, 2, ())
  | .limited .. => false

-- Two recursive occurrences in one rule, with the base case supplied by another rule.
private def doubling : Datalog Edge Edge := datalog {
  rule { scan }
  rule {
    from .facts join .facts on left.dst == right.src
    select { src := left.src, dst := right.dst }
  }
}

#guard (doubling.stage chain 3).contains (1, 4, ())
#guard (doubling.stage chain 2).length == 5

-- A different head schema and arithmetic can generate an infinite set.
private def upwards : Datalog Edge (shape { n : integer }) := datalog {
  rule { from .scan select { n := row.src } }
  rule { from .facts select { n := row.n + 1 } }
}

#guard match upwards.saturate [(0, 1, ())] 4 with
  | .limited xs _ => xs.length == 4 && xs.contains (3, ())
  | .complete .. => false

end Cohesive.Examples
