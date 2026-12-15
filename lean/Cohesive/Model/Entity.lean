import Cohesive.Model.Validation

namespace Cohesive

/-- A direct selector names exactly one field of the enclosing row. -/
def Path.directName : Path s k → Option String
  | .here (name := name) => some name
  | .next p => p.directName
  | .down .. => none

/-- An exact entity definition. The portable target addresses rows by two text fields. -/
structure Entity (s : Schema) where
  /-- Stable entity definition ID used in references and the portable catalog. -/
  id : String
  /-- Exact revision expected by references to this definition. -/
  revision : Nat
  /-- Text field identifying a row within its partition. -/
  identity : Path s.shape text
  /-- Text field selecting the local scope in which IDs are unique. -/
  partition : Path s.shape text
  /-- Require a named, versioned definition and two distinct top-level selectors. -/
  valid : id ≠ "" ∧ revision > 0 ∧ identity.directName.isSome ∧
    partition.directName.isSome ∧ identity.directName ≠ partition.directName := by decide

/-- Recover the schema index for a declaration such as `SingleOperation InventoryItem.schema …`. -/
abbrev Entity.schema {s : Schema} (_ : Entity s) := s

/-- The type index prevents passing an order key where an inventory key is expected. -/
structure EntityKey {s : Schema} (entity : Entity s) where
  /-- Partition in which to resolve the local ID. -/
  partition : String
  /-- Local ID, which may occur in another partition. -/
  id : String
  deriving DecidableEq, Repr

/-- Read both selectors from the same row under this exact entity definition. -/
def Entity.key (e : Entity s) (row : Record s.shape) : EntityKey e :=
  ⟨e.partition.read row, e.identity.read row⟩

/-- The target declaration supplies its identity selector. References stay in the
source partition and do not imply that a target row exists. -/
structure Reference (source : Entity s) where
  /-- Local field holding the related row’s ID. -/
  field : Path s.shape text
  /-- Shape and refinements that type the target declaration. -/
  targetSchema : Schema
  /-- Exact entity whose local ID the source field contains. -/
  target : Entity targetSchema
  /-- References use a direct text field distinct from the source partition selector. -/
  valid : field.directName.isSome ∧ field.directName ≠ source.partition.directName := by decide

/-- Bind a local ID field to a target entity. Resolution always uses the source partition. -/
def Entity.references (source : Entity s) (field : Path s.shape text) (target : Entity t)
    (valid : field.directName.isSome ∧ field.directName ≠ source.partition.directName := by decide) :
    Reference source := ⟨field, t, target, valid⟩

/-- Compute the target address from one source snapshot without reading any target row. -/
def Reference.key {source : Entity s} (r : Reference source) (row : Record s.shape) :
    EntityKey r.target :=
  ⟨source.partition.read row, r.field.read row⟩

theorem Reference.same_partition {source : Entity s} (r : Reference source)
    (row : Record s.shape) (other : Record r.targetSchema.shape)
    (matchesKey : r.key row = r.target.key other) :
    source.partition.read row = r.target.partition.read other :=
  congrArg EntityKey.partition matchesKey

end Cohesive
