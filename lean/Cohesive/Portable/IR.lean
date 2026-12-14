import Cohesive.Model.Entity
import Cohesive.Relations.Relation

namespace Cohesive.Portable.IR

/-- Look up one exact entity key and disclose only selected fields. Result names
may differ from source names. The projection preserves each field's type. -/
structure PointRead (root : Entity s) where
  /-- Stable name of the query, separate from the root entity ID and HTTP path. -/
  id : String
  /-- Version of the projection contract. The root carries its own revision. -/
  revision : Nat
  /-- Names, types and declaration order of the fields visible to the caller. -/
  result : Shape
  /-- One typed source path per output field. Unselected fields stay out of the result. -/
  project : Projection (Path s.shape) result
  /-- Require a name and a positive revision exactly representable in JavaScript. -/
  validIdentity : id ≠ "" ∧ 0 < revision ∧ revision < 2^53 := by decide
  /-- Require at least one named field and prevent duplicate JSON keys. -/
  validColumns : result.names ≠ [] ∧ "" ∉ result.names ∧ result.names.Nodup := by decide

/-- Evaluate the already resolved query over unique entity keys. Query ID and revision
identify the definition during linking, independently of row identity. A missing key
returns `none`. Duplicate keys violate the snapshot assumption and the first match wins. -/
def PointRead.eval {root : Entity s} (q : PointRead root) (rows : List (Record s.shape))
    (key : EntityKey root) : Option (Record q.result) :=
  (rows.find? fun row => root.key row == key).map fun row =>
    q.project.build (fun p => p.read row)

end Cohesive.Portable.IR
