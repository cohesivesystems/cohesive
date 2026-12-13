import Cohesive.Mapping

namespace Cohesive

/-- One output per source occurrence. A fallback permits a missing lookup.
Multiple matching occurrences always violate the contract. -/
structure Enrichment (source lookup target : Shape) where
  predicate : Expr source lookup flag
  project : Project source lookup target
  fallback : Option (Mapping source target) := none

namespace Enrichment

inductive Failure where
  | missing
  | ambiguous
  deriving Repr, DecidableEq

variable (e : Enrichment s l t) (rows : List (Record l))

def candidates (x : Record s) :=
  rows.filter fun y => e.predicate.eval x y

/-- Required lookups demand exactly one match, optional ones at most one. -/
def Valid (x : Record s) : Prop :=
  (e.candidates rows x).length = 1 ∨
    (e.candidates rows x).length = 0 ∧ e.fallback.isSome = true

def apply (x : Record s) : Except Failure (Record t) :=
  match e.candidates rows x with
  | [] => match e.fallback with
    | none => .error .missing
    | some m => .ok (m.apply x)
  | [y] => .ok (e.project.eval x y)
  | _ :: _ :: _ => .error .ambiguous

theorem success_iff (x : Record s) :
    (∃ y, e.apply rows x = .ok y) ↔ e.Valid rows x := by
  unfold apply Valid
  split
  · cases e.fallback <;> simp_all
  · simp_all
  · simp_all

/-- Fail at the first violating occurrence. Indices start at zero by default.
An error never exposes a partial batch as a successful mapping. -/
def applyAll (xs : List (Record s)) (index : Nat := 0) :
    Except (Nat × Failure) (List (Record t)) :=
  match xs with
  | [] => .ok []
  | x :: tail =>
    match e.apply rows x with
    | .error reason => .error (index, reason)
    | .ok y => (applyAll tail (index + 1)).map (y :: ·)

theorem total_iff (xs : List (Record s)) (index : Nat := 0) :
    (∃ ys, e.applyAll rows xs index = .ok ys) ↔ ∀ x ∈ xs, e.Valid rows x := by
  induction xs generalizing index with
  | nil => simp [applyAll]
  | cons x xs ih =>
    rw [List.forall_mem_cons, ← success_iff, ← ih (index + 1), applyAll]
    cases e.apply rows x <;> cases e.applyAll rows xs (index + 1) <;> simp [Except.map]

theorem cardinality {xs : List (Record s)} {ys : List (Record t)} {index : Nat}
    (ok : e.applyAll rows xs index = .ok ys) : ys.length = xs.length := by
  induction xs generalizing index ys with
  | nil => simp [applyAll] at ok; simp [← ok]
  | cons x xs ih =>
    rw [applyAll] at ok
    split at ok
    next => contradiction
    next =>
      cases h : e.applyAll rows xs (index + 1) <;> rw [h] at ok
      · cases ok
      · cases ok
        exact congrArg Nat.succ (ih h)

/-- Postcompose both the matched and fallback projections without changing
the predicate, multiplicity checks, or failure location. -/
def compose (m : Mapping t u) : Enrichment s l u :=
  ⟨e.predicate, e.project.fuse m, e.fallback.map (fun f => f.compose m)⟩

theorem compose_apply (m : Mapping t u) (x : Record s) :
    (e.compose m).apply rows x = (e.apply rows x).map m.apply := by
  simp only [apply, candidates, compose]
  split
  · cases e.fallback <;> simp [Except.map, Mapping.compose_apply]
  · simp [Project.fuse_eval, Except.map, Mapping.apply]
  · rfl

theorem right_identity (x : Record s) :
    (e.compose (Mapping.identity t)).apply rows x = e.apply rows x := by
  rw [compose_apply]
  cases e.apply rows x <;> simp [Except.map, Mapping.identity_apply]

theorem associative (m : Mapping t u) (n : Mapping u v) (x : Record s) :
    ((e.compose m).compose n).apply rows x = (e.compose (m.compose n)).apply rows x := by
  simp only [compose_apply]
  cases e.apply rows x <;> simp [Except.map, Mapping.compose_apply]

theorem fusion (m : Mapping t u) (xs : List (Record s)) (index : Nat := 0) :
    (e.compose m).applyAll rows xs index = (e.applyAll rows xs index).map (List.map m.apply) := by
  induction xs generalizing index with
  | nil => rfl
  | cons x xs ih =>
    rw [applyAll, applyAll, compose_apply, ih]
    cases e.apply rows x <;> cases e.applyAll rows xs (index + 1) <;> rfl

end Enrichment
end Cohesive
