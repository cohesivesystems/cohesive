import Cohesive.Relations.Mapping

namespace Cohesive

/-- One output per source occurrence. A fallback permits a missing lookup.
Multiple matching occurrences always violate the contract. -/
structure Enrichment (source lookup target : Shape) where
  predicate : Expr source lookup flag
  project : Project source lookup target
  fallback : Option (Mapping source target) := none

/-- Matching occurrences retain snapshot order, including equal rows. -/
def Expr.matchingRows (p : Expr s l flag) (rows : List (Record l)) (x : Record s) :=
  rows.filter fun y => p.eval x y

namespace Enrichment

inductive Failure where
  | missing
  | ambiguous
  /-- A keyed collection needs a nonempty identity unique within its owner. -/
  | invalidKey
  deriving Repr, DecidableEq

/-- The shared scalar/record lookup contract. Count occurrences before projection. -/
def admissible (xs : List α) (fallback : Option γ) : Prop :=
  xs.length = 1 ∨ xs.length = 0 ∧ fallback.isSome = true

def resolve (xs : List α) (project : α → β) (fallback : Option γ) (missing : γ → β) :
    Except Failure β :=
  match xs with
  | [] => match fallback with
    | none => .error .missing
    | some m => .ok (missing m)
  | [y] => .ok (project y)
  | _ :: _ :: _ => .error .ambiguous

theorem resolve_iff (xs : List α) (p : α → β) (f : Option γ) (d : γ → β) :
    (∃ y, resolve xs p f d = .ok y) ↔ admissible xs f := by
  unfold resolve admissible
  split <;> cases f <;> simp_all

/-- Stop on the first error, preserving its zero-based source position. -/
def batch (f : α → Except ε β) (xs : List α) (index : Nat) :
    Except (Nat × ε) (List β) :=
  match xs with
  | [] => .ok []
  | x :: tail =>
    match f x with
    | .error reason => .error (index, reason)
    | .ok y => (batch f tail (index + 1)).map (y :: ·)

theorem batch_iff (f : α → Except ε β) (xs : List α) (index : Nat) :
    (∃ ys, batch f xs index = .ok ys) ↔ ∀ x ∈ xs, ∃ y, f x = .ok y := by
  induction xs generalizing index with
  | nil => simp [batch]
  | cons x xs ih =>
    rw [List.forall_mem_cons, ← ih (index + 1), batch]
    cases f x <;> cases batch f xs (index + 1) <;> simp [Except.map]

theorem batch_order {f : α → Except ε β} {xs : List α} {ys : List β} {index : Nat}
    (ok : batch f xs index = .ok ys) :
    ys.length = xs.length ∧ ∀ i : Nat, ys[i]?.map Except.ok = xs[i]?.map f := by
  induction xs generalizing index ys with
  | nil => simp [batch] at ok; simp [ok]
  | cons x xs ih =>
    rw [batch] at ok
    split at ok
    · contradiction
    next y hy =>
      cases h : batch f xs (index + 1) <;> rw [h] at ok
      · cases ok
      · cases ok
        obtain ⟨len, ord⟩ := ih h
        refine ⟨congrArg Nat.succ len, ?_⟩
        intro i
        cases i with
        | zero => simp [hy]
        | succ i => exact ord i

variable (e : Enrichment s l t) (rows : List (Record l))

def candidates (x : Record s) :=
  e.predicate.matchingRows rows x

def Valid (x : Record s) : Prop := admissible (e.candidates rows x) e.fallback

def apply (x : Record s) : Except Failure (Record t) :=
  resolve (e.candidates rows x) (fun y => e.project.eval x y) e.fallback (fun m => m.apply x)

theorem success_iff (x : Record s) :
    (∃ y, e.apply rows x = .ok y) ↔ e.Valid rows x :=
  resolve_iff _ _ _ _

def applyAll (xs : List (Record s)) (index : Nat := 0) :=
  batch (e.apply rows) xs index

theorem total_iff (xs : List (Record s)) (index : Nat := 0) :
    (∃ ys, e.applyAll rows xs index = .ok ys) ↔ ∀ x ∈ xs, e.Valid rows x := by
  simp only [applyAll, batch_iff, success_iff]

theorem cardinality {xs : List (Record s)} {ys : List (Record t)} {index : Nat}
    (ok : e.applyAll rows xs index = .ok ys) : ys.length = xs.length :=
  (batch_order ok).1

/-- Postcompose both the matched and fallback projections without changing
the predicate, multiplicity checks, or failure location. -/
def compose (m : Mapping t u) : Enrichment s l u :=
  ⟨e.predicate, e.project.fuse m, e.fallback.map (fun f => f.compose m)⟩

theorem compose_apply (m : Mapping t u) (x : Record s) :
    (e.compose m).apply rows x = (e.apply rows x).map m.apply := by
  simp only [apply, candidates, compose, resolve]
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
  unfold applyAll
  induction xs generalizing index with
  | nil => rfl
  | cons x xs ih =>
    rw [batch, batch, compose_apply, ih]
    cases e.apply rows x <;> cases batch (e.apply rows) xs (index + 1) <;> rfl

end Enrichment

/-- Shared ordered collection semantics for a single lookup and catalog lookups. -/
def Project.gather (p : Project s l item) (pred : Expr s l flag)
    (rows : List (Record l)) (x : Record s) : List (Record item) :=
  (pred.matchingRows rows x).map fun y => p.eval x y

theorem Project.gather_sublist (p : Project s l item) (pred : Expr s l flag)
    {xs ys : List (Record l)} (h : xs.Sublist ys) (x : Record s) :
    (p.gather pred xs x).Sublist (p.gather pred ys x) :=
  (h.filter (fun y => pred.eval x y)).map (fun y => p.eval x y)

/-- An ordered zero-to-many lookup. The outer projection binds the source
and one computed list. Its designated field must expose that list unchanged. -/
structure CollectionEnrichment (source lookup target : Shape) where
  item : Shape
  destination : Path target (.collection item)
  predicate : Expr source lookup flag
  project : Project source lookup item
  assemble : Project source (.field "items" (.collection item) .nil) target
  exposes : Project.field destination assemble = .right .here

namespace CollectionEnrichment

variable (e : CollectionEnrichment s l t) (rows : List (Record l))

/-- Project exactly the matches, without sorting or deduplication. -/
def items (x : Record s) : List (Record e.item) :=
  e.project.gather e.predicate rows x

def apply (x : Record s) : Record t := e.assemble.eval x (e.items rows x, ())

def applyAll (xs : List (Record s)) : List (Record t) := xs.map (e.apply rows)

theorem cardinality (xs : List (Record s)) :
    (e.applyAll rows xs).length = xs.length := List.length_map _

theorem source_order (xs : List (Record s)) (i : Nat) :
    (e.applyAll rows xs)[i]? = xs[i]?.map (e.apply rows) := List.getElem?_map

/-- The following laws apply to the collection inside the actual result DTO. -/
theorem read_apply (x : Record s) :
    e.destination.read (e.apply rows x) = e.items rows x := by
  unfold apply
  rw [← Project.field_eval, e.exposes]
  rfl

theorem match_cardinality (x : Record s) :
    (e.destination.read (e.apply rows x)).length =
      rows.countP (fun y => e.predicate.eval x y) := by
  rw [read_apply, items, Project.gather, List.length_map, List.countP_eq_length_filter]
  rfl

theorem match_order (x : Record s) (i : Nat) :
    (e.destination.read (e.apply rows x))[i]? =
      (e.predicate.matchingRows rows x)[i]?.map (fun y => e.project.eval x y) := by
  rw [read_apply, items, Project.gather, List.getElem?_map]

/-- Ordered chunks may be evaluated separately and concatenated in input order. -/
theorem append (more : List (Record l)) (x : Record s) :
    e.items (rows ++ more) x = e.items rows x ++ e.items more x := by
  simp only [items, Project.gather, Expr.matchingRows, List.filter_append, List.map_append]

theorem sublist {xs ys : List (Record l)} (h : xs.Sublist ys) (x : Record s) :
    (e.items xs x).Sublist (e.items ys x) :=
  e.project.gather_sublist e.predicate h x

end CollectionEnrichment
end Cohesive
