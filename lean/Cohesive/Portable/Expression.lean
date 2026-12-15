import Cohesive.Model.Core

/-!
# Portable scalar expressions

Resolve authoring paths once. Each consumer chooses the type of a field
reference, so a workflow row, a transition input and a nested query path
retain their own scope. No projection or interpreter callback is retained.
-/
namespace Cohesive.Portable.IR

/-- A scalar expression indexed by its result kind and parameterized by
the field references admitted in its evaluation context. -/
inductive Expression (F : Type) : Scalar → Type where
  /-- Exact scalar constant, including its enum membership when applicable. -/
  | lit {k : Scalar} (value : k.Val) : Expression F k
  /-- A resolved reference to a value of the expected kind. -/
  | field {k : Scalar} (path : F) : Expression F k
  /-- Both operands have the same scalar type and enum revision. -/
  | eq {k : Scalar} (a b : Expression F k) : Expression F .flag
  /-- Inclusive integer comparison. -/
  | le (a b : Expression F .integer) : Expression F .flag
  /-- Short-circuit conjunction. -/
  | both (a b : Expression F .flag) : Expression F .flag
  /-- Evaluate only the selected Boolean alternative. -/
  | choose (p a b : Expression F .flag) : Expression F .flag
  /-- Exact addition, subject to the target's overflow obligations. -/
  | add (a b : Expression F .integer) : Expression F .integer
  /-- Exact subtraction with the same intermediate range obligations. -/
  | sub (a b : Expression F .integer) : Expression F .integer

private def same [BEq F] : {k : Scalar} → Expression F k → Expression F k → Bool
  | k, .lit a, .lit b => k.equal a b
  | _, .field a, .field b => a == b
  | _, .eq (k := k) a b, .eq (k := l) c d =>
    if h : l = k then same a (h ▸ c) && same b (h ▸ d) else false
  | _, .le a b, .le c d | _, .both a b, .both c d
  | _, .add a b, .add c d | _, .sub a b, .sub c d => same a c && same b d
  | _, .choose p a b, .choose q c d => same p q && same a c && same b d
  | _, _, _ => false

instance [BEq F] : BEq (Expression F k) := ⟨same⟩

/-- Distinguish the two lexical roots even when their paths have equal names.
The containing operation assigns meaning to each root. -/
inductive Selection (α : Type) where
  /-- Observation, row or left join input. -/
  | left (path : α)
  /-- Command, parameter record or right join input. -/
  | right (path : α)
  deriving BEq

/-- Check the current native and Wasm literal range before encoding. -/
def checkInteger (n : Int) : Except String Unit := do
  unless Int64.minValue.toInt ≤ n && n ≤ Int64.maxValue.toInt do
    throw s!"integer literal {n} exceeds signed 64-bit range"

/-- Project the executable scalar fragment. Callers resolve each binding and
register or reject enum literals. Arithmetic admission is context dependent. -/
def Expression.lower [Monad m] [MonadExceptOf String m]
    (left : ∀ {k}, Path s (.scalar k) → m F) (right : ∀ {k}, Path c (.scalar k) → m F)
    (useEnum : EnumSchema → m Unit) : {k : Scalar} → Expr s c (.scalar k) → m (Expression F k)
  | .enumeration e, .lit v => do
    useEnum e
    return .lit v
  | .integer, .lit n => do
    ofExcept (checkInteger n)
    return .lit n
  | .text, .lit v | .flag, .lit v => pure (.lit v)
  | _, .left p => do return .field (← left p)
  | _, .right p => do return .field (← right p)
  | _, .eq a b => do return .eq (← lower left right useEnum a) (← lower left right useEnum b)
  | _, .le a b => do return .le (← lower left right useEnum a) (← lower left right useEnum b)
  | _, .both a b => do return .both (← lower left right useEnum a) (← lower left right useEnum b)
  | _, .choose p a b => do
    return .choose (← lower left right useEnum p) (← lower left right useEnum a) (← lower left right useEnum b)
  | _, .add a b => do return .add (← lower left right useEnum a) (← lower left right useEnum b)
  | _, .sub a b => do return .sub (← lower left right useEnum a) (← lower left right useEnum b)
  | _, .get .. => throw "unsupported object expression"

end Cohesive.Portable.IR
