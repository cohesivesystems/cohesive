import Cohesive.Model.Core

/-!
# Transition event contracts

Contract identity is independent of payload shape. Membership evidence is
erased at runtime. Each emission keeps the type of its own payload even when
a decision carries several kinds of event.
-/
namespace Cohesive

/-- One independently revisioned domain fact. -/
structure EventContract where
  /-- Stable semantic identity, independent of Lean names and delivery routes. -/
  id : String
  /-- Exact revision shared by every use of this definition. -/
  revision : Nat
  /-- Field order and types of one payload. -/
  fields : Shape
  /-- Every reference must be named and exactly representable in TypeScript. -/
  valid : id ≠ "" ∧ 0 < revision ∧ revision < 2^53 := by decide
  deriving DecidableEq

/-- A transition either has an existing anonymous output type or a closed
list of named contracts. An empty list admits no emission. -/
inductive Events where
  /-- Original homogeneous event representation, including text. -/
  | plain (kind : Contract)
  /-- Independently identifiable event types in signature order. -/
  | named (contracts : List EventContract)
  deriving DecidableEq

instance : Coe Contract Events := ⟨.plain⟩
instance : Coe Shape Events := ⟨fun s => .plain (object s)⟩
instance : Coe EventContract Events := ⟨fun e => .named [e]⟩
instance : Coe (List EventContract) Events := ⟨.named⟩

/-- A payload indexed by a declared contract, before or after evaluation. -/
structure Emitted (events : List EventContract) (F : Shape → Type) where
  /-- The exact contract chosen by the author. -/
  contract : EventContract
  /-- The record must have exactly the chosen contract's fields. -/
  payload : F contract.fields
  /-- Evidence includes the revision and shape, even for like-shaped events. -/
  declared : contract ∈ events := by decide

/-- Typed expressions for one emission at this transition site. -/
abbrev Events.Term (s c : Shape) : Events → Type
  | .plain k => Expr s c k
  | .named es => Emitted es (fun fields => Expr s c (object fields))

/-- A single intent in the ordered decision, before any delivery. -/
abbrev Events.Value : Events → Type
  | .plain k => Cohesive.Value k
  | .named es => Emitted es Record

/-- Evaluate on the same immutable inputs as assignments and guards. -/
@[simp] def Events.eval (x : Record s) (y : Record c) : {e : Events} → e.Term s c → e.Value
  | .plain _, v => Expr.eval x y v
  | .named _, v => ⟨v.contract, v.payload.eval x y, v.declared⟩

end Cohesive
