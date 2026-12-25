import Cohesive.Transitions.Events
import Cohesive.Storage.Materialization

/-! Immutable occurrences from before/after images or transition publications.
A source carries no destination, transport or delivery identity. -/
namespace Cohesive.Storage
open Portable

/-- The row image supplying one field of an update observation. -/
inductive ChangeImage where
  /-- Read the row immediately before the committed update. -/
  | before
  /-- Read its committed replacement. -/
  | after
  deriving BEq, Lean.ToJson

/-- A named field in an occurrence payload. -/
structure ChangeColumn where
  /-- Public name in the projected occurrence. -/
  label : String
  /-- Choose the old or new row. -/
  image : ChangeImage
  /-- Required text field in that row. -/
  field : String
  deriving BEq, Lean.ToJson

/-- The initial fragment selects committed updates where one required text
field changes. Projection names and image choices are ordered and explicit. -/
structure UpdateProjection where
  /-- Exact identity of the change projection. -/
  target : IR.Ref
  /-- Entity whose committed updates are observed. -/
  subject : IR.Ref
  /-- Emit only if this field differs between the two images. -/
  changed : String
  /-- Payload fields in declaration order. -/
  columns : List ChangeColumn
  deriving BEq, Lean.ToJson

/-- Resolve all paths against the same entity before erasing the shape.
The deployment rejects synthetic, nested and unbound stored fields. -/
def UpdateProjection.define (id : String) (revision : Nat) (entity : Entity s)
    (changed : Path s.shape text) (columns : List (String × ChangeImage × Path s.shape text)) :
    UpdateProjection :=
  ⟨⟨id, revision⟩, ⟨entity.id, entity.revision⟩, changed.directName.getD "",
    columns.map fun (label, image, path) => ⟨label, image, path.directName.getD ""⟩⟩

/-- Reference interpretation over required text fields of two committed
images. A missing input is a broken source contract, never a null update.
The storage adapter supplies occurrence identity after this decision. -/
def UpdateProjection.observe (stream : UpdateProjection) (before after : List (String × String)) :
    Except String (Option (List (String × String))) := do
  let read := fun (row : List (String × String)) (name : String) =>
    match row.lookup name with | some v => Except.ok v | none => Except.error s!"missing change field '{name}'"
  if (← read before stream.changed) == (← read after stream.changed) then return none
  let values ← stream.columns.mapM fun column => do
    let row := match column.image with | .before => before | .after => after
    return (column.label, ← read row column.field)
  return some values

/-- A complete mutation input of a maintained relation. The logical role
owns the stream identity. Row identity can be local to a parent and must
never be used as the identity of a particular mutation. -/
structure ChangeInput where
  /-- Stable reference scoped by catalog revision, logical source and role. -/
  target : IR.Ref
  /-- Complete logical row, including columns omitted by the destination. -/
  row : Shape
  /-- Direct identity column. -/
  key : String
  /-- Scope of a child key. Moves preserve both owner images. -/
  owner? : Option String
  deriving BEq

/-- Insert, update and delete share a layout. Absence of both images is invalid. -/
def changeFields (row : Shape) : Shape :=
  .field "before" (.optional row) (.field "after" (.optional row) .nil)

section
-- The maintenance roots own the input schema and key scope. As with
-- published events, a stream reference never duplicates its declaration.
local instance : Lean.ToJson ChangeInput := ⟨fun c => Lean.toJson c.target⟩

-- The linked transition owns the canonical payload schema. Keep the full
-- contract through Lean admission, then project only its exact reference.
local instance : Lean.ToJson EventContract :=
  ⟨fun e => Lean.toJson (IR.Ref.mk e.id e.revision)⟩

/-- A stream describes immutable occurrences independently of their storage.
Changes preserve full images. Updates filter and project pairs of rows.
Publications observe named facts from all
eligible commands or one exact producer, in transition emission order. -/
inductive Stream where
  /-- Every insert, replacement and deletion of one logical catalog input. -/
  | changes : ChangeInput → Stream
  /-- Occurrences selected from committed row changes. -/
  | updates : UpdateProjection → Stream
  /-- Named event contract, optionally restricted to one exact transition. -/
  | published : EventContract → Option IR.Ref → Stream
  deriving BEq, Lean.ToJson
end

/-- A change identifies a catalog role, an update a projection and a publication an event. -/
def Stream.target : Stream → IR.Ref
  | .changes c => c.target
  | .updates change => change.target
  | .published event _ => ⟨event.id, event.revision⟩

/-- Only a publication can select an exact emitting transition. -/
def Stream.publisher? : Stream → Option IR.Ref
  | .published _ producer => producer
  | .changes _ | .updates _ => none

/-- The stable ordered layout of a committed change projection. -/
def ChangeColumn.layout (columns : List ChangeColumn) : Shape :=
  columns.foldr (fun col rest => Shape.field col.label text rest) .nil

/-- The logical row type excludes occurrence identity and time. Both are
retained separately, even when the query projects away every field. -/
def Stream.fields : Stream → Shape
  | .changes c => changeFields c.row
  | .published event _ => event.fields
  | .updates u => ChangeColumn.layout u.columns

/-- All committed publications of this exact event in the linked application. -/
def Stream.events (event : EventContract) : Stream := .published event none

/-- A retained result keyed by occurrence. Equal projected values from two
publications remain distinct. Replaying one occurrence preserves its identity. -/
structure StreamView where
  /-- Underlying source shared by independent subscriptions. -/
  stream : Stream
  /-- Refresh and freshness requirements of this subscription. -/
  maintenance : Maintenance
  /-- Stable consumer identity. The unnamed subscription uses the stream target. -/
  subscription? : Option IR.Ref := none
  deriving BEq, Lean.ToJson

/-- Give a consumer its own delivery, replay and pause state. Multiple GETs
on the same view continue to share a single subscription. -/
def StreamView.subscribe (view : StreamView) (id : String) (revision : Nat) : StreamView :=
  { view with subscription? := some ⟨id, revision⟩ }

/-- Identity of the maintained collection, independent of source occurrence IDs. -/
def StreamView.target (view : StreamView) : IR.Ref :=
  view.subscription?.getD view.stream.target

end Cohesive.Storage
