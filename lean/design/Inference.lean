import Std

/- Standalone exploration for Lean 4.36.0. Run with 'lean Inference.lean'.
   Exact integer reference arithmetic isolates the batching question.
   No claim about floating-point kernels or a particular runtime. -/
namespace Cohesive.InferenceStudy

/-- The width is part of the type. The batch dimension is variable. -/
abbrev Row (width : Nat) := Fin width → Int

/-- A graph exposes its input and output widths. -/
inductive Graph : Nat → Nat → Type where
  | dense (weight : Fin n → Fin m → Int) (bias : Row m) : Graph n m
  | relu : Graph n n
  | centerBatch : Graph n n
  | seq (first : Graph n k) (second : Graph k m) : Graph n m

/-- Mean of a column with integer floor division. Empty batches produce no rows. -/
def columnMean (rows : List (Row n)) (j : Fin n) : Int :=
  (rows.map fun row => row j).sum / (rows.length : Int)

/-- Reference semantics. Each output position corresponds to an input position. -/
def Graph.run : Graph n m → List (Row n) → List (Row m)
  | .dense weight bias, rows =>
      rows.map fun row j =>
        bias j + ((List.finRange _).map fun i => row i * weight i j).sum
  | .relu, rows => rows.map fun row j => max 0 (row j)
  | .centerBatch, rows => rows.map fun row j => row j - columnMean rows j
  | .seq f g, rows => g.run (f.run rows)

/-- A conservative compiler pass. False means no certificate from this pass. -/
def Graph.canBatch : Graph n m → Bool
  | .dense .. | .relu => true
  | .centerBatch => false
  | .seq f g => f.canBatch && g.canBatch

/-- Merging two requests preserves their ordered results under reference semantics. -/
theorem Graph.batchSound (g : Graph n m) (ok : g.canBatch = true)
    (xs ys : List (Row n)) :
    g.run (xs ++ ys) = g.run xs ++ g.run ys := by
  induction g with
  | dense | relu => simp [Graph.run]
  | centerBatch => simp [Graph.canBatch] at ok
  | seq f g hf hg =>
    obtain ⟨a, b⟩ := Bool.and_eq_true_iff.mp ok
    simp only [Graph.run, hf a, hg b]

/-- A width-two hidden layer with weights [1, -1] followed by ReLU and summation. -/
def scorer : Graph 1 1 :=
  .seq (.dense (m := 2) (fun _ j => if j.val == 0 then 1 else -1) (fun _ => 0))
    (.seq .relu (.dense (fun _ _ => 1) (fun _ => 0)))

/-- Same signature, different semantics across requests. -/
def centered : Graph 1 1 := .seq scorer .centerBatch

def scores (g : Graph 1 1) (xs : List Int) : List Int :=
  (g.run (xs.map fun x _ => x)).map fun row => row 0

example : scorer.canBatch = true := by decide
example : centered.canBatch = false := by decide
example : scores centered [2, 6] ≠ scores centered [2] ++ scores centered [6] := by decide

#eval (scores scorer [2] ++ scores scorer [6], scores scorer [2, 6])
#eval (scores centered [2] ++ scores centered [6], scores centered [2, 6])
#print axioms Graph.batchSound
end Cohesive.InferenceStudy
