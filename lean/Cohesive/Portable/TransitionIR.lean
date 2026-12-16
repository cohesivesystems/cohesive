import Cohesive.Portable.EntityIR
import Cohesive.Transitions.Events

/-!
# Finite transition IR

A command has one observation and one normalized input. Reads always select
the original bindings, even after writes to the private candidate. The entity
module supplies its invariant, seeds, references and repository separately.
-/
namespace Cohesive.Portable.IR.Transition

/-- Transitions use the owning entity's portable identity policy. -/
abbrev Subject := IR.Subject

/-- The left binding is the original observation and the right binding is
the normalized command. Each selector identifies one direct scalar field. -/
abbrev Term := Expression (Selection String)

/-- A transition either uses text outputs or record events and an exact
closed outcome. The contract covers guards and every successful return. -/
inductive Outputs where
  /-- Legacy text emissions and a vocabulary derived from all exits. -/
  | text
  /-- Ordered event fields and a domain-owned enum. -/
  | closed (event : Events) (result : EnumSchema)
  deriving DecidableEq

/-- Portable exits are constants. A closed exit carries membership evidence. -/
inductive Outcome : Outputs → Type where
  /-- Literal domain result. -/
  | text (value : String) : Outcome .text
  /-- A member of the command's exact result contract. -/
  | closed (value : Case result) : Outcome (.closed event result)

/-- Stable semantic identity used by the response table and the runtime. -/
def Outcome.id : Outcome outputs → String
  | .text value => value
  | .closed value => value.id

instance : BEq (Outcome outputs) := ⟨fun a b => a.id == b.id⟩

/-- A computed event column. The surrounding projection fixes its name,
position and type and excludes nested objects from this target profile. -/
inductive Column : Contract → Type where
  /-- Scalar expression of the declared kind. -/
  | scalar (value : Term k) : Column (.scalar k)

/-- An emission is an intent. Interpreters preserve order and publish only
the selected successful path's intents with its candidate. -/
inductive Emission : Outputs → Type where
  /-- A single computed text value. -/
  | text (value : Term .text) : Emission .text
  /-- Exactly one expression per event field in schema order. -/
  | record (fields : Projection Column event) : Emission (.closed (.plain (object event)) result)
  /-- Each intent selects a declared contract and its own typed projection. -/
  | named (value : Emitted events (Projection Column)) : Emission (.closed (.named events) result)

private def sameFields : Projection Column s → Projection Column s → Bool
  | .nil, .nil => true
  | .cons (.scalar a) xs, .cons (.scalar b) ys => a == b && sameFields xs ys

instance : BEq (Emission outputs) where
  beq
    | .text a, .text b => a == b
    | .record a, .record b => sameFields a b
    | .named a, .named b =>
      if h : b.contract = a.contract then sameFields a.payload (h ▸ b.payload) else false

/-- A scalar assignment retaining the selected field's kind after path resolution. -/
structure Write where
  /-- Direct mutable observation field. -/
  name : String
  /-- Resolved target kind, including any exact enum. -/
  kind : Scalar
  /-- Compute the replacement against the original bindings. -/
  value : Term kind

instance : BEq Write where
  beq a b := a.name == b.name && if h : b.kind = a.kind then a.value == (h ▸ b.value) else false

/-- Finite ordered decision tree. Both successors of a branch terminate. -/
inductive Body (outputs : Outputs) where
  /-- Update the private candidate and continue. -/
  | set (write : Write) (next : Body outputs)
  /-- Append one event and continue. -/
  | emit (event : Emission outputs) (next : Body outputs)
  /-- Evaluate only the selected continuation. -/
  | branch (test : Term .flag) (yes no : Body outputs)
  /-- Finish with an applied outcome. -/
  | ret (value : Outcome outputs)
  deriving BEq

/-- The two normalization triggers are independent. -/
inductive Trigger where
  /-- Supply a value for an absent key. -/
  | missing
  /-- Replace an explicit null. -/
  | nullValue
  deriving BEq

/-- An ordered scalar substitution before validation. -/
structure Default where
  /-- Direct input field. -/
  name : String
  /-- Condition for replacement. -/
  trigger : Trigger
  /-- Exact scalar type selected by the field. -/
  kind : Scalar
  /-- Typed replacement including enum membership. -/
  value : kind.Val

instance : BEq Default where
  beq a b := a.name == b.name && a.trigger == b.trigger &&
    if h : b.kind = a.kind then a.kind.equal a.value (h ▸ b.value) else false

/-- Input validation sees only the normalized command. -/
inductive Check where
  /-- Pure condition over command fields. -/
  | predicate (test : Expression String .flag)
  /-- Inclusive UTF-16 length limits. -/
  | length (lo hi : Nat)
  /-- Inclusive record count limits. -/
  | count (lo hi : Nat)
  deriving BEq

/-- One diagnostic-bearing check after schema refinements. -/
structure Rule where
  /-- Field receiving a diagnostic when the check fails. -/
  field : String
  /-- Predicate or size requirement. -/
  check : Check
  /-- Stable diagnostic ID. -/
  code : String
  /-- Default explanation. -/
  message : String
  deriving BEq

/-- The semantic payload compared during command linking. Source, route,
repository and verification evidence belong to the enclosing application. -/
structure Definition where
  /-- The same exact observation and key contract used by reads and initializers. -/
  owner : EntityContract
  /-- Normalized command shape with its refinements. -/
  input : SchemaDefinition
  /-- Missing-key and explicit-null substitutions in declaration order. -/
  defaults : List Default
  /-- Additional ordered input requirements. -/
  rules : List Rule
  /-- Common event and result contract. -/
  outputs : Outputs
  /-- First false predicate rejects with the corresponding result. -/
  guards : List (Term .flag × Outcome outputs)
  /-- Run only when every guard passed. -/
  body : Body outputs

/-- Identity policy for the addressed observation. -/
def Definition.subject (d : Definition) : Subject := d.owner.subject

/-- The original state shape with its refinements. -/
def Definition.observation (d : Definition) : SchemaDefinition := d.owner.schema

instance : BEq Definition where
  beq a b := a.owner == b.owner &&
    a.input == b.input && a.defaults == b.defaults && a.rules == b.rules &&
    if h : b.outputs = a.outputs then
      a.guards == (h ▸ b.guards) && a.body == (h ▸ b.body)
    else false

/-- Applied outcomes on all return paths, including both sides of a branch. -/
def Body.exits : Body outputs → List String
  | .set _ rest | .emit _ rest => exits rest
  | .branch _ yes no => exits yes ++ exits no
  | .ret value => [value.id]

/-- Ordered response identities. Closed commands include unreachable cases.
Text commands retain the first occurrence across guards and body exits. -/
def Definition.outcomeIds (d : Definition) : List String :=
  match d.outputs with
  | .closed _ e => e.cases.map Prod.fst
  | .text => (d.guards.map (·.2.id) ++ d.body.exits).eraseDups

/-- Identity and diagnostic provenance surrounding a command definition. -/
abbrev Document := IR.Document Definition

end Cohesive.Portable.IR.Transition
