import Cohesive.Relations.Batched

namespace Cohesive
namespace Enrichment

/-- Split at batch boundaries, distributing the spare workers between
subtrees. Each leaf reuses the sequential chunk executor at its global offset. -/
def parallel (f : α → Except ε β) (size : {n : Nat // 0 < n})
    (spare : Nat) (xs : List α) (offset : Nat) : Except (Nat × ε) (List β) :=
  if spare = 0 ∨ xs.length ≤ size.val then batched f xs size offset
  else
    let chunks := (xs.length + size.val - 1) / size.val
    let parts := xs.splitAt (((chunks + 1) / 2) * size.val)
    let (left, right) := Parallel.pair
      (fun _ => parallel f size (spare / 2) parts.1 offset)
      (fun _ => parallel f size (spare - 1 - spare / 2) parts.2 (offset + parts.1.length))
    match left with
    | .error err => .error err
    | .ok out => right.map (out ++ ·)
termination_by spare
decreasing_by all_goals omega

theorem parallel_exact (f : α → Except ε β) (size : {n : Nat // 0 < n})
    (spare : Nat) (xs : List α) (offset : Nat) :
    parallel f size spare xs offset = batch f xs offset := by
  induction spare using Nat.strongRecOn generalizing xs offset with
  | ind n ih =>
    rw [parallel]
    split
    · exact batched_exact _ _ _ _
    · simp only [Parallel.pair_eq, ih (n / 2) (by omega), ih (n - 1 - n / 2) (by omega),
        List.splitAt_eq]
      generalize ((xs.length + size.val - 1) / size.val + 1) / 2 * size.val = cut
      have h := batch_append f (xs.take cut) (xs.drop cut) offset
      rw [List.take_append_drop] at h
      rw [h]
      cases batch f (xs.take cut) offset <;> rfl

end Enrichment

namespace Prepared

/-- Execute consecutive batches with at most lanes concurrent batch workers. -/
def runParallel {ref : α → Except ε β} (plan : Prepared ref) (xs : List α)
    (size lanes : Nat) (hs : 0 < size := by decide) (_hl : 0 < lanes := by decide) :=
  Enrichment.parallel plan.run ⟨size, hs⟩ (lanes - 1) xs 0

theorem runParallel_exact {ref : α → Except ε β} (plan : Prepared ref) (xs : List α)
    (size lanes : Nat) (hs : 0 < size) (hl : 0 < lanes) :
    plan.runParallel xs size lanes hs hl = Enrichment.batch ref xs 0 := by
  rw [runParallel, Enrichment.parallel_exact, funext plan.correct]

/-- Total counterpart for collection projections. -/
def mapParallel {ref : α → β} (plan : Prepared ref) (xs : List α)
    (size lanes : Nat) (hs : 0 < size := by decide) (_hl : 0 < lanes := by decide) : List β :=
  match Enrichment.parallel (fun x => Except.ok (ε := Empty) (plan.run x))
      ⟨size, hs⟩ (lanes - 1) xs 0 with
  | .ok ys => ys
  | .error (_, impossible) => nomatch impossible

theorem mapParallel_exact {ref : α → β} (plan : Prepared ref) (xs : List α)
    (size lanes : Nat) (hs : 0 < size) (hl : 0 < lanes) :
    plan.mapParallel xs size lanes hs hl = xs.map ref := by
  rw [mapParallel, Enrichment.parallel_exact, pure_batch, funext plan.correct]

end Prepared

theorem Enrichment.parallel_applyAll (e : Enrichment s l t) (rows : List (Record l))
    (xs : List (Record s)) (size lanes : Nat) (hs : 0 < size) (hl : 0 < lanes) :
    (e.prepare rows).runParallel xs size lanes hs hl = e.applyAll rows xs :=
  Prepared.runParallel_exact _ _ _ _ _ _

theorem CollectionEnrichment.parallel_applyAll (e : CollectionEnrichment s l t)
    (rows : List (Record l)) (xs : List (Record s)) (size lanes : Nat)
    (hs : 0 < size) (hl : 0 < lanes) :
    (e.prepare rows).mapParallel xs size lanes hs hl = e.applyAll rows xs :=
  Prepared.mapParallel_exact _ _ _ _ _ _

namespace MultiEnrichment

variable (e : MultiEnrichment s c t) (db : Record c) (xs : List (Record s))
  (fields size lanes : Nat) (hf : 0 < fields) (hs : 0 < size) (hl : 0 < lanes)

/-- Every choice of field concurrency, batch size and batch concurrency
computes the same ordered result, including the entire error payload. -/
theorem parallel_applyAll :
    (e.prepareParallel db fields hf).runParallel xs size lanes hs hl = e.applyAll db xs :=
  Prepared.runParallel_exact _ _ _ _ _ _

theorem parallel_order {ys : List (Record t)}
    (ok : (e.prepareParallel db fields hf).runParallel xs size lanes hs hl = .ok ys) :
    ys.length = xs.length ∧ ∀ i : Nat, ys[i]?.map Except.ok = xs[i]?.map (e.apply db) := by
  rw [parallel_applyAll] at ok
  exact ⟨e.cardinality db ok, e.source_order db ok⟩

theorem parallel_failure (i : Nat) (field : String) (reason : Enrichment.Failure) :
    (e.prepareParallel db fields hf).runParallel xs size lanes hs hl = .error (i, field, reason) ↔
      e.applyAll db xs = .error (i, field, reason) := by rw [parallel_applyAll]

end MultiEnrichment
end Cohesive
