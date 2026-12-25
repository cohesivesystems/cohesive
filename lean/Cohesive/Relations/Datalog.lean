import Cohesive.Relations.Relation

namespace Cohesive

/-- Positive rules sharing one head schema. The input snapshot is fixed during
evaluation. Each occurrence of `.facts` refers to the previous round. -/
structure Datalog (db fact : Shape) where
  rules : List (Query db fact (some fact))

namespace Datalog

variable (p : Datalog db f) (rows : List (Record db))

/-- One consequence step over a predicate, possibly infinite. Each rule firing
has finite support, so only a finite list of known premises is required. -/
def step (known : Record f → Prop) (z : Record f) : Prop :=
  ∃ q ∈ p.rules, ∃ xs, (∀ x ∈ xs, known x) ∧ z ∈ q.evalWith rows xs

theorem step_monotone {a b : Record f → Prop} (h : ∀ x, a x → b x) :
    ∀ z, p.step rows a z → p.step rows b z := by
  rintro z ⟨q, hq, xs, hx, hz⟩
  exact ⟨q, hq, xs, fun x m => h x (hx x m), hz⟩

/-- Models contain the consequences of all their rules. -/
def Model (known : Record f → Prop) := ∀ z, p.step rows known z → known z

/-- Intersection of all models, independent of any execution bound. -/
def lfp (z : Record f) := ∀ known, p.Model rows known → known z

theorem least {known : Record f → Prop} (h : p.Model rows known) :
    ∀ z, p.lfp rows z → known z := fun _ hz => hz known h

theorem closed : p.Model rows (p.lfp rows) := by
  intro z hz known h
  exact h z (p.step_monotone rows (p.least rows h) z hz)

theorem fixed (z : Record f) : p.step rows (p.lfp rows) z ↔ p.lfp rows z := by
  refine ⟨p.closed rows z, fun hz => hz _ ?_⟩
  exact p.step_monotone rows (p.closed rows)

theorem monotone {xs ys : List (Record db)} (h : xs ⊆ ys) :
    ∀ z, p.lfp xs z → p.lfp ys z := by
  apply p.least
  rintro z ⟨q, hq, fs, hf, hz⟩
  exact p.closed ys z ⟨q, hq, fs, hf, q.monotoneWith h (fun _ m => m) hz⟩

variable [DecidableEq (Record f)]

/-- Synchronous bottom-up evaluation with set semantics at rule boundaries. -/
def advance (xs : List (Record f)) : List (Record f) :=
  (p.rules.flatMap fun q => q.evalWith rows xs).eraseDups

theorem advance_exact (xs : List (Record f)) (z : Record f) :
    z ∈ p.advance rows xs ↔ p.step rows (· ∈ xs) z := by
  simp only [advance, List.mem_eraseDups, List.mem_flatMap]
  constructor
  · rintro ⟨q, hq, hz⟩
    exact ⟨q, hq, xs, fun _ m => m, hz⟩
  · rintro ⟨q, hq, fs, hf, hz⟩
    exact ⟨q, hq, q.monotoneWith (fun _ m => m) (fun {x} m => hf x m) hz⟩

def stage : Nat → List (Record f)
  | 0 => []
  | n + 1 => p.advance rows (stage n)

theorem increasing (n : Nat) : p.stage rows n ⊆ p.stage rows (n + 1) := by
  induction n with
  | zero => simp [stage]
  | succ n ih =>
    intro z hz
    rw [stage, advance_exact] at hz ⊢
    exact p.step_monotone rows (fun _ m => ih m) z hz

theorem stage_subset {i j : Nat} (h : i ≤ j) : p.stage rows i ⊆ p.stage rows j := by
  induction h with
  | refl => exact fun _ m => m
  | step _ ih => exact List.Subset.trans ih (p.increasing rows _)

theorem sound (n : Nat) : ∀ z ∈ p.stage rows n, p.lfp rows z := by
  induction n with
  | zero => simp [stage]
  | succ n ih =>
    intro z hz
    rw [stage, advance_exact] at hz
    exact p.closed rows z (p.step_monotone rows ih z hz)

private theorem cover (xs : List (Record f)) (h : ∀ x ∈ xs, ∃ n, x ∈ p.stage rows n) :
    ∃ n, xs ⊆ p.stage rows n := by
  induction xs with
  | nil => exact ⟨0, by simp⟩
  | cons x xs ih =>
    obtain ⟨i, hi⟩ := h x (by simp)
    obtain ⟨j, hj⟩ := ih (fun y hy => h y (by simp [hy]))
    refine ⟨max i j, ?_⟩
    intro y hy
    rcases List.mem_cons.mp hy with rfl | mem
    · exact p.stage_subset rows (Nat.le_max_left i j) hi
    · exact p.stage_subset rows (Nat.le_max_right i j) (hj mem)

/-- Every entailed fact appears in some finite round, even if the whole
relation never stabilizes. -/
theorem finite_derivation (z : Record f) :
    p.lfp rows z ↔ ∃ n, z ∈ p.stage rows n := by
  refine ⟨fun hz => hz (fun y => ∃ n, y ∈ p.stage rows n) ?_, fun ⟨n, hn⟩ => p.sound rows n z hn⟩
  rintro y ⟨q, hq, fs, hf, hy⟩
  obtain ⟨n, hn⟩ := p.cover rows fs hf
  refine ⟨n + 1, ?_⟩
  rw [stage, advance_exact]
  exact ⟨q, hq, fs, fun _ m => hn m, hy⟩

/-- A finite model bounds the whole computation. All entailed facts then
occur together at some finite stage. -/
theorem finite_saturation (bound : List (Record f)) (h : p.Model rows (· ∈ bound)) :
    ∃ n, ∀ z, z ∈ p.stage rows n ↔ p.lfp rows z := by
  classical
  let entailed := bound.filter (fun z => decide (p.lfp rows z))
  have exactBound : ∀ z, z ∈ entailed ↔ p.lfp rows z := by
    intro z
    simp only [entailed, List.mem_filter, decide_eq_true_eq]
    exact ⟨And.right, fun hz => ⟨p.least rows h z hz, hz⟩⟩
  obtain ⟨n, hn⟩ := p.cover rows entailed
    (fun z m => (p.finite_derivation rows z).mp ((exactBound z).mp m))
  exact ⟨n, fun z => ⟨p.sound rows n z, fun hz => hn ((exactBound z).mpr hz)⟩⟩

/-- Only completed results certify absence. Exhaustion still certifies each
returned fact. Proofs are erased when the evaluator runs. -/
inductive Result (p : Datalog db f) (rows : List (Record db)) where
  | complete (facts : List (Record f)) (exactFacts : ∀ z, z ∈ facts ↔ p.lfp rows z)
  | limited (facts : List (Record f)) (valid : ∀ z ∈ facts, p.lfp rows z)

private def loop (xs : List (Record f)) (valid : ∀ z ∈ xs, p.lfp rows z) :
    Nat → p.Result rows
  | 0 => .limited xs valid
  | fuel + 1 =>
    let next := p.advance rows xs
    if h : next.all (fun z => decide (z ∈ xs)) then
      have model : p.Model rows (· ∈ xs) := by
        intro z hz
        exact of_decide_eq_true (List.all_eq_true.mp h z ((p.advance_exact rows xs z).mpr hz))
      .complete xs (fun z => ⟨valid z, p.least rows model z⟩)
    else
      have soundNext : ∀ z ∈ next, p.lfp rows z := by
        intro z hz
        exact p.closed rows z (p.step_monotone rows valid z ((p.advance_exact rows xs z).mp hz))
      loop next soundNext fuel

/-- Run at most the given number of rule rounds, including the closure check. -/
def saturate (budget : Nat) : p.Result rows :=
  p.loop rows [] (by simp) budget

def Result.isComplete : Result p rows → Bool
  | .complete .. => true
  | .limited .. => false

section
variable {p rows}

/-- Three-way membership at the selected budget. A witnessed tuple is
sound even when more rounds are needed. Only closure certifies absence
from the derivation, and says nothing about completeness of the inputs. -/
def Result.lookup (result : p.Result rows) (z : Record f) : Option Bool :=
  match result with
  | .complete facts _ => some (decide (z ∈ facts))
  | .limited facts _ => if z ∈ facts then some true else none

/-- A definitive answer agrees with the least fixed point of this snapshot. -/
theorem Result.lookup_sound (result : p.Result rows) (z : Record f) {answer : Bool}
    (h : result.lookup z = some answer) : answer = true ↔ p.lfp rows z := by
  cases result with
  | complete facts exactFacts =>
    simp only [lookup, Option.some.injEq] at h
    rw [← h, decide_eq_true_eq, exactFacts]
  | limited facts valid =>
    simp only [lookup] at h
    split at h
    · next hz => simp [← Option.some.inj h, valid z hz]
    · contradiction

end

private theorem loop_complete (k n : Nat)
    (valid : ∀ z ∈ p.stage rows n, p.lfp rows z)
    (exactAt : ∀ z, z ∈ p.stage rows (n + k) ↔ p.lfp rows z) :
    (p.loop rows (p.stage rows n) valid (k + 1)).isComplete = true := by
  induction k generalizing n with
  | zero =>
    rw [loop]
    split
    · rfl
    next h =>
      exfalso
      apply h
      apply List.all_eq_true.mpr
      intro z hz
      exact decide_eq_true ((exactAt z).mpr (p.sound rows (n + 1) z hz))
  | succ k ih =>
    rw [loop]
    split
    · rfl
    · apply ih (n + 1)
      rwa [show n + 1 + k = n + (k + 1) by omega]

/-- A finite upper model guarantees that some budget suffices for certified completion. -/
theorem terminates (bound : List (Record f)) (h : p.Model rows (· ∈ bound)) :
    ∃ budget, (p.saturate rows budget).isComplete = true := by
  obtain ⟨n, hn⟩ := p.finite_saturation rows bound h
  exact ⟨n + 1, p.loop_complete rows n 0 (p.sound rows 0) (by simpa using hn)⟩

end Datalog
end Cohesive
