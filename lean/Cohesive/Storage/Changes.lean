import Cohesive.Storage.Materialization

/-! An update stream describes the immutable fact captured from the two
images of one row. It has no destination, transport or delivery identity. -/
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
structure ChangeStream where
  target : IR.Ref
  subject : IR.Ref
  changed : String
  columns : List ChangeColumn
  deriving BEq, Lean.ToJson

/-- Resolve all paths against the same entity before erasing the shape.
The deployment rejects synthetic, nested and unbound stored fields. -/
def ChangeStream.define (id : String) (revision : Nat) (entity : Entity s)
    (changed : Path s.shape text) (columns : List (String × ChangeImage × Path s.shape text)) :
    ChangeStream :=
  ⟨⟨id, revision⟩, ⟨entity.id, entity.revision⟩, changed.directName.getD "",
    columns.map fun (label, image, path) => ⟨label, image, path.directName.getD ""⟩⟩

/-- Reference interpretation over required text fields of two committed
images. A missing input is a broken source contract, never a null update.
The storage adapter supplies occurrence identity after this decision. -/
def ChangeStream.observe (stream : ChangeStream) (before after : List (String × String)) :
    Except String (Option (List (String × String))) := do
  let read := fun (row : List (String × String)) (name : String) =>
    match row.lookup name with | some v => Except.ok v | none => Except.error s!"missing change field '{name}'"
  if (← read before stream.changed) == (← read after stream.changed) then return none
  let values ← stream.columns.mapM fun column => do
    let row := match column.image with | .before => before | .after => after
    return (column.label, ← read row column.field)
  return some values

/-- A retained result keyed by occurrence. Equal projected values from two
updates remain distinct. Replaying one occurrence preserves its identity. -/
structure ChangeView where
  stream : ChangeStream
  maintenance : Maintenance
  deriving BEq, Lean.ToJson

end Cohesive.Storage
