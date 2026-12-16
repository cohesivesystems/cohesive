import Cohesive.Relations.Indexed

namespace Cohesive
namespace Enrichment

/-- A boundary between consecutive source ranges preserves global offsets and
the first failure. Only a successful prefix permits evaluating the suffix. -/
theorem batch_append (f : α → Except ε β) (xs ys : List α) (offset : Nat) :
    batch f (xs ++ ys) offset =
      match batch f xs offset with
      | .error err => .error err
      | .ok out => (batch f ys (offset + xs.length)).map (out ++ ·) := by
  induction xs generalizing offset with
  | nil =>
    simp only [List.nil_append, batch, List.length_nil, Nat.add_zero]
    cases batch f ys offset <;> rfl
  | cons x xs ih =>
    rw [List.cons_append, batch, batch, ih]
    rw [List.length_cons, show offset + (xs.length + 1) = offset + 1 + xs.length by omega]
    cases f x <;> cases batch f xs (offset + 1) <;>
      cases batch f ys (offset + 1 + xs.length) <;> rfl

-- Keep one input chunk live and accumulate completed outputs in reverse.
private def loop (f : α → Except ε β) (extra : Nat) (xs : List α) (offset : Nat)
    (acc : List β) : Except (Nat × ε) (List β) :=
  match xs with
  | [] => .ok acc.reverse
  | x :: tail =>
    let parts := tail.splitAt extra
    match batch f (x :: parts.1) offset with
    | .error err => .error err
    | .ok out => loop f extra parts.2 (offset + out.length) (out.reverseAux acc)
termination_by xs.length
decreasing_by simp [List.splitAt_eq]; omega

private theorem loop_exact (f : α → Except ε β) (extra : Nat) (xs : List α)
    (offset : Nat) (acc : List β) :
    loop f extra xs offset acc = (batch f xs offset).map (acc.reverse ++ ·) := by
  cases xs with
  | nil => simp [loop, batch, Except.map]
  | cons x tail =>
    rw [loop, List.splitAt_eq]
    have h := batch_append f (x :: tail.take extra) (tail.drop extra) offset
    rw [List.cons_append, List.take_append_drop] at h
    rw [h]
    cases eq : batch f (x :: tail.take extra) offset with
    | error => rfl
    | ok out =>
      simp only
      rw [loop_exact, (batch_order eq).1]
      cases batch f (tail.drop extra) (offset + (x :: tail.take extra).length) <;>
        simp [Except.map, List.reverseAux_eq]
termination_by xs.length
decreasing_by simp; omega

/-- Process nonempty chunks of at most size.val rows, sharing a single row
executor. Empty input succeeds immediately. -/
def batched (f : α → Except ε β) (xs : List α) (size : {n : Nat // 0 < n})
    (offset : Nat := 0) :=
  loop f (size.val - 1) xs offset []

theorem batched_exact (f : α → Except ε β) (xs : List α) (size : {n : Nat // 0 < n})
    (offset : Nat := 0) :
    batched f xs size offset = batch f xs offset := by
  rw [batched, loop_exact]
  cases batch f xs offset <;> rfl

end Enrichment

namespace Prepared

/-- Execute checked plans with one shared set of indexes across all batches. -/
def runBatched {ref : α → Except ε β} (plan : Prepared ref) (xs : List α)
    (size : Nat) (positive : 0 < size := by decide) :=
  Enrichment.batched plan.run xs ⟨size, positive⟩

theorem runBatched_exact {ref : α → Except ε β} (plan : Prepared ref) (xs : List α)
    (size : Nat) (positive : 0 < size) :
    plan.runBatched xs size positive = Enrichment.batch ref xs 0 := by
  rw [runBatched, Enrichment.batched_exact, funext plan.correct]

theorem pure_batch (f : α → β) (xs : List α) (i : Nat) :
    Enrichment.batch (fun x => (Except.ok (ε := Empty) (f x))) xs i = .ok (xs.map f) := by
  induction xs generalizing i with
  | nil => rfl
  | cons x xs ih => rw [Enrichment.batch, ih]; rfl

/-- The total collection API uses the same executor with an uninhabited error type. -/
def mapBatched {ref : α → β} (plan : Prepared ref) (xs : List α)
    (size : Nat) (positive : 0 < size := by decide) : List β :=
  match Enrichment.batched (fun x => (Except.ok (ε := Empty) (plan.run x))) xs ⟨size, positive⟩ with
  | .ok ys => ys
  | .error (_, impossible) => nomatch impossible

theorem mapBatched_exact {ref : α → β} (plan : Prepared ref) (xs : List α)
    (size : Nat) (positive : 0 < size) :
    plan.mapBatched xs size positive = xs.map ref := by
  rw [mapBatched, Enrichment.batched_exact, pure_batch, funext plan.correct]

end Prepared

theorem Enrichment.indexed_exact (e : Enrichment s l t) (rows : List (Record l))
    (xs : List (Record s)) (size : Nat) (h : 0 < size) :
    (e.prepare rows).runBatched xs size h = e.applyAll rows xs :=
  Prepared.runBatched_exact _ _ _ _

theorem CollectionEnrichment.indexed_exact (e : CollectionEnrichment s l t)
    (rows : List (Record l)) (xs : List (Record s)) (size : Nat) (h : 0 < size) :
    (e.prepare rows).mapBatched xs size h = e.applyAll rows xs :=
  Prepared.mapBatched_exact _ _ _ _

namespace MultiEnrichment

variable (e : MultiEnrichment s c t) (db : Record c)
  (xs : List (Record s)) (size : Nat) (h : 0 < size)

/-- Equality includes exact source and match order, duplicate occurrences,
optional defaults and the first failing source index, field and reason. -/
theorem indexed_exact :
    (e.prepare db).runBatched xs size h = e.applyAll db xs :=
  Prepared.runBatched_exact _ _ _ _

theorem indexed_order {ys : List (Record t)}
    (ok : (e.prepare db).runBatched xs size h = .ok ys) :
    ys.length = xs.length ∧ ∀ i : Nat, ys[i]?.map Except.ok = xs[i]?.map (e.apply db) := by
  rw [indexed_exact] at ok
  exact ⟨e.cardinality db ok, e.source_order db ok⟩

theorem indexed_failure (i : Nat) (field : String) (reason : Enrichment.Failure) :
    (e.prepare db).runBatched xs size h = .error (i, field, reason) ↔
      e.applyAll db xs = .error (i, field, reason) := by rw [indexed_exact]

end MultiEnrichment
end Cohesive
