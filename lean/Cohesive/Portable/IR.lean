import Lean.Data.Json
import Cohesive.Model.Entity
import Cohesive.Relations.Relation

namespace Cohesive.Portable.IR

/-- Isolation of one transaction attempt, shared by processes and imports.
The deployment's session default is independent of this per-attempt demand. -/
inductive Isolation where
  /-- Each statement observes committed data and its own earlier writes. -/
  | readCommitted
  /-- One transaction snapshot. Write skew remains possible. -/
  | snapshot
  /-- Successful attempts must be equivalent to some serial ordering. -/
  | serializable
  deriving BEq, Lean.ToJson

/-- Exact dependency, independent of the node or endpoint using it. -/
structure Ref where
  /-- Stable catalog identity. -/
  id : String
  /-- Positive, exact revision. -/
  revision : Nat
  deriving Lean.ToJson, Lean.FromJson, BEq

/-- A versioned semantic payload and its diagnostic provenance. The linker
compares the target and payload independently of the source location.
Each definition family supplies its own transport projection. -/
structure Document (α : Type) where
  /-- Exact catalog identity of the operation. -/
  target : Ref
  /-- Declaration location recorded in the packaged artifact. -/
  source : String
  /-- Typed payload shared by interpreters. -/
  definition : α

/-- An external key or a versioned root with in-record key selectors. -/
inductive Subject where
  /-- The adapter supplies identity separately. -/
  | external (id : String)
  /-- The row owns both key fields. Neither can be written by a command. -/
  | declared (root : Ref) (identity partition : String)
  deriving BEq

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

/-- Construct one candidate for a fresh local ID. The identity slot must be
empty in the template. All other fields, including scope, come from the model. -/
structure Create (root : Entity s) where
  /-- Stable operation name, independent of the HTTP route. -/
  id : String
  /-- Revision of the initializer, independent of the root revision. -/
  revision : Nat
  /-- Typed initial values in the declaration order of the root schema. -/
  initial : Record s.shape
  /-- Prevent a supplied ID from being silently overwritten. -/
  vacant : root.identity.read initial = "" := by decide
  /-- Require a named, positive and browser-representable revision. -/
  validIdentity : id ≠ "" ∧ 0 < revision ∧ revision < 2^53 := by decide

/-- The adapter supplies the ID. A collision produces no candidate. The caller
must check row safety and publish under the same isolation as the absence check. -/
def Create.eval {root : Entity s} (op : Create root) (rows : List (Record s.shape))
    (id : String) : Option (Record s.shape) :=
  let candidate := root.identity.write id op.initial
  if rows.any fun row => root.key row == root.key candidate then none else some candidate

end Cohesive.Portable.IR
