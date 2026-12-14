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

/-- Reference semantics over a snapshot with unique entity keys. -/
def PointRead.eval {root : Entity s} (q : PointRead root) (rows : List (Record s.shape))
    (key : EntityKey root) : Option (Record q.result) :=
  (rows.find? fun row => root.key row == key).map fun row =>
    q.project.build (fun p => p.read row)

end Cohesive.Portable.IR
