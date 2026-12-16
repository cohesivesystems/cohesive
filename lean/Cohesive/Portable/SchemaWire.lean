import Cohesive.Portable.SchemaIR

/-!
# Schema contracts for the portable JSON profile

Semantic shapes index records in Lean. The wire layout flattens their
field spine, replaces enum definitions by catalog IDs and keeps ordered
field pairs. Rust projects these declarations into its Serde types.
-/
namespace Cohesive.Portable.Wire
open Lean (Json toJson)

/-- One slot on the wire. Imports admit required records. Only query
inference can produce optional slots. -/
inductive Kind where
  /-- JSON boolean. -/
  | flag
  /-- Checked signed integer. -/
  | integer
  /-- Exact Unicode text. -/
  | text
  /-- Exact schema resolved in the containing catalog. -/
  | «enum» (id : String)
  /-- Ordered collection of rows. -/
  | collection (fields : List (String × Kind))
  /-- Required record from an import or scalar subquery. -/
  | object (fields : List (String × Kind))
  /-- Matched row or absence from an outer join. -/
  | optional (fields : List (String × Kind))

/-- Ordered slots. The Rust newtype is transparent in both directions. -/
abbrev Layout := List (String × Kind)

private def tag (name : String) (value : Json) := Json.mkObj [(name, value)]

mutual
  private def kindJson : Kind → Json
    | .flag => .str "flag"
    | .integer => .str "integer"
    | .text => .str "text"
    | .«enum» id => tag "enum" (.str id)
    | .collection items => tag "collection" (toJson (layoutJson items))
    | .object items => tag "object" (toJson (layoutJson items))
    | .optional items => tag "optional" (toJson (layoutJson items))

  private def layoutJson : List (String × Kind) → List (String × Json)
    | [] => []
    | (name, kind) :: rest => (name, kindJson kind) :: layoutJson rest
end

instance : Lean.ToJson Kind := ⟨kindJson⟩

/-- Register a full enum before replacing its declaration with an ID. -/
def scalarKind : Scalar → IR.Lower Kind
  | .flag => pure .flag
  | .integer => pure .integer
  | .text => pure .text
  | .enumeration e => do return .«enum» (← IR.registerEnum e)

/-- Shared layout for declared rows, commands and workflow parameters. -/
def fields (allowLists : Bool) (s : Shape) : IR.Lower Layout :=
  IR.layout scalarKind Kind.collection allowLists s

/-- Encode the full layout after the caller checks its own container rules. -/
def nestedFields : Shape → IR.Lower Layout
  | .nil => pure []
  | .field name k rest => do
    let kind ← match k with
      | .scalar kind => scalarKind kind
      | .object child => do pure (Kind.object (← nestedFields child))
      | .collection child => do pure (Kind.collection (← nestedFields child))
      | .optional child => do pure (Kind.optional (← nestedFields child))
    return (name, kind) :: (← nestedFields rest)

/-- Only the portable view erases ordering proofs. The reader checks
the intervals again when binding them to concrete fields. -/
private def refinementJson (r : Refinement) : Json :=
  let bounds := match r.bounds with
    | .range lo hi _ => tag "range" (toJson (lo, hi))
    | .length lo hi _ => tag "length" (toJson (lo, hi))
  Json.mkObj [("id", .str r.id), ("revision", toJson r.revision), ("code", .str r.code),
    ("message", .str r.message), ("bounds", bounds)]

local instance : Lean.ToJson Refinement := ⟨refinementJson⟩

/-- Sorted, shared refinement definitions and their ordered field bindings. -/
structure Refinements where
  /-- One entry per referenced identity. -/
  schemas : List Refinement
  /-- Observation field to refinement ID. -/
  state : List (String × String)
  /-- Command or workflow parameter to refinement ID. -/
  command : List (String × String)
  deriving Lean.ToJson

/-- A declared entity with key selectors flattened from the checked subject.
The owning operation carries its refinement bindings separately. -/
structure Entity where
  /-- Stable type identity. -/
  id : String
  /-- Exact declared revision. -/
  revision : Nat
  /-- Ordered row slots. -/
  fields : Layout
  /-- Local key field. -/
  identity : String
  /-- Independent scope field. -/
  partition : String
  deriving Lean.ToJson

/-- A local row ID interpreted in the owning row's partition. -/
structure Reference where
  /-- Field containing the ID. -/
  field : String
  /-- Referenced entity identity. -/
  target : String
  /-- Required revision of the target contract. -/
  revision : Nat
  deriving Lean.ToJson

/-- Root and directly referenced contracts in deterministic order. -/
structure Domain where
  /-- Catalog sorted by entity ID. -/
  entities : List Entity
  /-- Reference edges sorted by field name. -/
  references : List Reference
  deriving Lean.ToJson

/-- Flattened operation and owner identities for a named point read. -/
structure Read where
  /-- Projection identity. -/
  id : String
  /-- Exact revision of the projection. -/
  revision : Nat
  /-- Owning declared entity. -/
  target : String
  /-- Exact revision of the owning row contract. -/
  targetRevision : Nat
  /-- Output names paired with their source fields, in output order. -/
  columns : List (String × String)
  deriving Lean.ToJson

end Cohesive.Portable.Wire
