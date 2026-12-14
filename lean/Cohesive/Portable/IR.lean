import Cohesive.Model.Entity
import Cohesive.Relations.Relation

namespace Cohesive.Portable.IR

/-- Look up one exact entity key and disclose only selected fields. Result names
may differ from source names. The projection preserves each field's type. -/
structure PointRead (root : Entity s) where
  id : String
  revision : Nat
  result : Shape
  project : Projection (Path s.shape) result
  validIdentity : id ≠ "" ∧ 0 < revision ∧ revision < 2^53 := by decide
  validColumns : result.names ≠ [] ∧ "" ∉ result.names ∧ result.names.Nodup := by decide

/-- Evaluate the already resolved query over unique entity keys. Query ID and revision
identify the definition during linking, independently of row identity. -/
def PointRead.eval {root : Entity s} (q : PointRead root) (rows : List (Record s.shape))
    (key : EntityKey root) : Option (Record q.result) :=
  (rows.find? fun row => root.key row == key).map fun row =>
    q.project.build (fun p => p.read row)

end Cohesive.Portable.IR
