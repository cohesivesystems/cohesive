import Cohesive.Transitions.Events
import Cohesive.Storage.Materialization

/-! Immutable occurrences from before/after images or transition publications.
A source carries no destination, transport or delivery identity. -/
namespace Cohesive.Storage
open Portable

/-- The row image supplying one field of an update observation. -/
inductive ChangeImage where
  | before
  | after
  deriving BEq, Lean.ToJson

/-- A named field in an occurrence payload. -/
structure ChangeColumn where
  label : String
  image : ChangeImage
  field : String
  deriving BEq, Lean.ToJson

/-- The initial fragment selects committed updates where one required text
field changes. Projection names and image choices are ordered and explicit. -/
structure UpdateProjection where
  target : IR.Ref
  subject : IR.Ref
  changed : String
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

section
-- The linked transition owns the canonical payload schema. Keep the full
-- contract through Lean admission, then project only its exact reference.
local instance : Lean.ToJson EventContract :=
  ⟨fun e => Lean.toJson (IR.Ref.mk e.id e.revision)⟩

/-- A stream describes immutable occurrences independently of their storage.
Updates observe two row images. Publications observe named facts from all
eligible commands or one exact producer, in transition emission order. -/
inductive Stream where
  | updates : UpdateProjection → Stream
  | published : EventContract → Option IR.Ref → Stream
  deriving BEq, Lean.ToJson
end

/-- Updates have a projection identity. Published facts inherit the event identity. -/
def Stream.target : Stream → IR.Ref
  | .updates change => change.target
  | .published event _ => ⟨event.id, event.revision⟩

/-- All committed publications of this exact event in the linked application. -/
def Stream.events (event : EventContract) : Stream := .published event none

/-- A retained result keyed by occurrence. Equal projected values from two
publications remain distinct. Replaying one occurrence preserves its identity. -/
structure StreamView where
  stream : Stream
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
