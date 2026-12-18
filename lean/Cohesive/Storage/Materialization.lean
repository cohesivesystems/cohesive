import Cohesive.Portable.IR

/-! A stored result belongs to a query. The choice of physical representation
and any public routes are independent of this semantic requirement. -/
namespace Cohesive.Storage
open Portable

/-- Required visibility of a maintained query result. -/
inductive Maintenance where
  /-- Commit all derived changes with the source, or roll back both. -/
  | transactional
  deriving BEq, Lean.ToJson

/-- One maintained result per entity. Its identity is the exact query reference. -/
structure Materialization where
  /-- Source schema inferred from the query. -/
  schema : Schema
  /-- Exact owner of the projected data. -/
  root : Entity schema
  /-- The same projection can independently serve direct reads. -/
  projection : IR.PointRead root
  /-- A text field of the result. Admission also requires the source identity. -/
  key : Path projection.result text
  /-- Commit requirement to discharge during realization. -/
  maintenance : Maintenance

/-- Keep the key selector typed against the actual query result. -/
def Materialization.define {root : Entity s} (q : IR.PointRead root)
    (key : Path q.result text) (maintenance : Maintenance) : Materialization :=
  ⟨s, root, q, key, maintenance⟩

end Cohesive.Storage
