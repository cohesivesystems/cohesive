import Cohesive.Model.Validation

namespace Cohesive

/-- A direct selector names exactly one field of the enclosing row. -/
def Path.directName : Path s k → Option String
  | .here (name := name) => some name
  | .next p => p.directName
  | .down .. => none

/-- An exact entity definition. The portable target addresses rows by two text fields. -/
structure Entity (s : Schema) where
  id : String
  revision : Nat
  identity : Path s.shape text
  partition : Path s.shape text
  valid : id ≠ "" ∧ revision > 0 ∧ identity.directName.isSome ∧
    partition.directName.isSome ∧ identity.directName ≠ partition.directName := by decide

abbrev Entity.schema {s : Schema} (_ : Entity s) := s

/-- The type index prevents passing an order key where an inventory key is expected. -/
structure EntityKey {s : Schema} (entity : Entity s) where
  partition : String
  id : String
  deriving DecidableEq, Repr

def Entity.key (e : Entity s) (row : Record s.shape) : EntityKey e :=
  ⟨e.partition.read row, e.identity.read row⟩

/-- The target declaration supplies its identity selector. References stay in the
source partition and do not imply that a target row exists. -/
structure Reference (source : Entity s) where
  field : Path s.shape text
  targetSchema : Schema
  target : Entity targetSchema
  valid : field.directName.isSome ∧ field.directName ≠ source.partition.directName := by decide

def Entity.references (source : Entity s) (field : Path s.shape text) (target : Entity t)
    (valid : field.directName.isSome ∧ field.directName ≠ source.partition.directName := by decide) :
    Reference source := ⟨field, t, target, valid⟩

def Reference.key {source : Entity s} (r : Reference source) (row : Record s.shape) :
    EntityKey r.target :=
  ⟨source.partition.read row, r.field.read row⟩

theorem Reference.same_partition {source : Entity s} (r : Reference source)
    (row : Record s.shape) (other : Record r.targetSchema.shape)
    (matchesKey : r.key row = r.target.key other) :
    source.partition.read row = r.target.partition.read other :=
  congrArg EntityKey.partition matchesKey

end Cohesive
