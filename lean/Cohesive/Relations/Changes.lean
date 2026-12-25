import Cohesive.Relations.Rooted
import Cohesive.Relations.Temporal
import Cohesive.Portable.Flow

/-!
# Complete changes over a logical source

A role selects a collection in a versioned catalog. Its path distinguishes
two uses of one shape. Its key and optional owner identify a row, independently
of any subscriber, checkpoint, provider or observation token.
-/
namespace Cohesive
open Portable

/-- A scoped reference whose components can contain arbitrary separators. -/
def Synchronization.site (owner : IR.Ref) (role : String) (input := "") : IR.Ref :=
  ⟨(Lean.toJson [owner.id, role, input]).compress, owner.revision⟩

/-- The same role has one stream identity in a declaration, an inferred
subscription and a linked scan. Only an unbound graph lacks a history name. -/
def Synchronization.changeRef (schema : IR.Ref) (history : Option String) (name : String) : IR.Ref :=
  let stream := (history.map (Synchronization.site schema "stream" ·)).getD schema
  Synchronization.site stream "feed" name

/-- A collection's identity within a source snapshot. All three selectors
are direct paths. A child key is local to its owner. -/
structure ChangeRole (db : Shape) where
  /-- Row shape inferred from the selected collection. -/
  {row : Shape}
  /-- Logical role, distinct even when several roles have identical rows. -/
  path : Path db (.collection row)
  /-- Required text identity. -/
  key : Path row text
  /-- Parent key for a locally unique child. -/
  owner : Option (Path row text) := none
  /-- The complete-image profile supports only direct fields. -/
  direct : path.directName.isSome ∧ key.directName.isSome ∧
    owner.all (·.directName.isSome) := by decide

/-- The durable name of this collection within the catalog. -/
def ChangeRole.name (r : ChangeRole db) : String :=
  r.path.directName.get r.direct.1

/-- A named logical source with a versioned schema and unambiguous input
roles. Multiple consumers can select different subsets of these roles. -/
structure ChangeCatalog where
  /-- Complete source layout including any collections without a stream. -/
  db : Shape
  /-- Source identity and revision, independent of any projected view. -/
  schema : IR.Ref
  /-- Logical name of the history. -/
  name : String
  /-- Collections whose mutations can be observed. -/
  roles : List (ChangeRole db)
  /-- Use the same bounds as subscription admission. -/
  valid : Flow.validRef schema ∧ Get.validPartition name ∧
    name.utf8ByteSize ≤ 128 := by decide
  /-- One identity rule per role, regardless of declaration order. -/
  distinct : (roles.map ChangeRole.name).Nodup := by decide

/-- Resolve a role during linking, independently of physical delivery. -/
def ChangeCatalog.lookup? (c : ChangeCatalog) (name : String) : Option Storage.ChangeInput := do
  let role ← c.roles.find? (·.name == name)
  return ⟨Synchronization.changeRef c.schema (some c.name) role.name, role.row,
    role.key.directName.get role.direct.2.1, role.owner.bind Path.directName⟩

/-- Select a declared collection with a typed path. The result reduces to
its complete row schema for the ordinary relational binder. -/
def ChangeCatalog.input (c : ChangeCatalog) (path : Path c.db (.collection row))
    (present : (path.directName.bind c.lookup?).isSome := by decide) : Storage.ChangeInput :=
  (path.directName.bind c.lookup?).get present

/-- Read all committed inserts, updates and deletes with the ordinary
temporal query operators. No subscription or provider is required. -/
def Storage.ChangeInput.changes (input : ChangeInput) : StreamRelation :=
  .scan (.changes input)

/-- Attach evidence supplied by the source authority. Each mutation needs
its own token and time coordinates, even within a single delivery. -/
def Storage.ChangeInput.observe (input : ChangeInput) (scope : IR.Ref) (partition token : String)
    (time : Temporal.Time) (change : Rooted.Change input.row) : Temporal.Occurrence :=
  let (before, after) := change.images
  ⟨scope, partition, token, time, .changes input, (before, after, ())⟩

end Cohesive
