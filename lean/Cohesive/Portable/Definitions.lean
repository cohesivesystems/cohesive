import Cohesive.Portable.IR

/-!
# Exact definition references

A source-level `Ref` resolves a local symbol. Publication binds that symbol
to its normalized content and the complete pins of its direct dependencies.
The application manifest owns the root and public bindings separately.
-/
namespace Cohesive.Portable.IR

/-- Namespace of an independently versioned definition. The constructor
names are wire tags. Local row keys and continuation labels are not definitions. -/
inductive DefinitionKind where
  /-- Versioned entity row layout and key selectors. -/
  | entity
  /-- Stable enum case IDs and wire tokens. -/
  | enumeration
  /-- Versioned event payload independent of the producing transition. -/
  | event
  /-- Validation bounds and diagnostic contract. -/
  | refinement
  /-- One command with its owning state contract. -/
  | transition
  /-- Named point projection. -/
  | read
  /-- Collection creation template. -/
  | initializer
  /-- Logical query over an ordered source catalog. -/
  | query
  /-- Process body, result contract and local calls. -/
  | workflow
  deriving BEq, Lean.ToJson, Lean.FromJson

/-- A revision is exact only together with its content fingerprint.
The digest is lowercase SHA-256 under the definition profile. -/
structure DefinitionRef where
  /-- Definition namespace. -/
  kind : DefinitionKind
  /-- Identity selected by the linker. -/
  target : Ref
  /-- Semantic digest including direct dependency pins. -/
  fingerprint : String
  deriving BEq, Lean.ToJson, Lean.FromJson

/-- One member of the canonical definition index. -/
structure DefinitionPin where
  /-- Exact identity of this definition. -/
  reference : DefinitionRef
  /-- Unique direct edges in canonical order. -/
  dependencies : List DefinitionRef
  deriving BEq, Lean.ToJson, Lean.FromJson

end Cohesive.Portable.IR
