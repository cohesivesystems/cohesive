import Cohesive.Portable.SchemaWire
import Cohesive.Portable.Navigation
import Cohesive.Portable.IR

/-!
# Rooted snapshot projections

One output per root in source order. A nullable foreign key permits a
missing edge only when its value is null. A present reference always
requires a target. Each child identity is local to its owner.
-/
namespace Cohesive.Portable.Wire

/-- One named flat input with a direct text identity. -/
structure MappingSource where
  /-- Input array in the snapshot. -/
  name : String
  /-- Required field set with scalar kinds. -/
  fields : Layout
  /-- Direct text columns that additionally admit JSON null. -/
  nullable : List String
  /-- Unique key within a source or within a single owner. -/
  key : String
  /-- Public label and selected direct field, in declaration order. -/
  columns : List (String × String)
  deriving Lean.ToJson

/-- A scalar relation. Nullability belongs to the root's foreign key. -/
structure MappingLookup where
  /-- Stable relationship name for diagnostics. -/
  relationship : String
  /-- Root column referencing the target key. -/
  foreignKey : String
  /-- Matching row supplies these columns. -/
  input : MappingSource
  deriving Lean.ToJson

/-- A collection ordered by numeric sequence and then ordinal child ID. -/
structure MappingChildren where
  /-- Name of the output array. -/
  label : String
  /-- Child column referencing the root key. -/
  owner : String
  /-- Ascending signed integer field. -/
  sequence : String
  /-- Source of projected child rows. -/
  input : MappingSource
  deriving Lean.ToJson

/-- Portable profile for one finite rooted projection. -/
structure RootedSpec where
  /-- Exact operation identity. -/
  target : IR.Ref
  /-- Lean declaration location. -/
  source : String
  /-- Ordered output driver. -/
  root : MappingSource
  /-- Resolve in this order for deterministic failures. -/
  lookups : List MappingLookup
  /-- Independent collections, each grouped by its own owner key. -/
  children : List MappingChildren
  deriving Lean.ToJson

end Cohesive.Portable.Wire

namespace Cohesive.Rooted
open Portable

/-- A named input and its typed projection. Nullability applies at the
snapshot boundary only and does not change the entity scalar algebra. -/
structure Input (s : Shape) where
  /-- Exact name of the input bag. -/
  name : String
  /-- Source identity, local to an owner for child bags. -/
  key : Path s text
  /-- Text columns that can carry a null in this snapshot. -/
  nullable : List (Path s text) := []
  /-- Columns contributed by this input. -/
  columns : RecordProjection s

/-- A root-to-one relationship with a statically checked text reference. -/
structure Lookup (s : Shape) where
  /-- Target row type inferred from the input. -/
  {row : Shape}
  /-- Diagnostic relationship name. -/
  name : String
  /-- Foreign key selected from the root. -/
  via : Path s text
  /-- Target lookup and projection. -/
  input : Input row

/-- A root-to-many relationship. -/
structure Children where
  /-- Child row type inferred from the input. -/
  {row : Shape}
  /-- Collection name. -/
  label : String
  /-- Child input. -/
  input : Input row
  /-- Child field referencing its owner. -/
  owner : Path row text
  /-- Primary sort key. Ties use the child identity. -/
  sequence : Path row integer

/-- Typed source of an immutable snapshot mapping. -/
structure Mapping (s : Shape) where
  /-- Stable mapping identity. -/
  id : String
  /-- Positive semantic revision. -/
  revision : Nat
  /-- Source location for diagnostics. -/
  source : String
  /-- Root input and projection. -/
  root : Input s
  /-- Required matches for all present keys. -/
  lookups : List (Lookup s) := []
  /-- Independent child collections. -/
  children : List Children := []

private def direct (p : Path s k) : Except String String :=
  match p.directName with
  | some name => .ok name
  | none => .error "expected a direct mapping column"

private def lowerInput {s : Shape} (i : Input s) : Except String Wire.MappingSource := do
  let (fields, enums) ← (Wire.fields false s).run {}
  unless enums.isEmpty do throw "snapshot mappings require primitive fields"
  let key ← direct i.key
  let nullable ← i.nullable.mapM direct
  if i.name.isEmpty || nullable.contains key || nullable.eraseDups != nullable then
    throw s!"invalid source or nullability in {i.name}"
  i.columns.checkLabels []
  let columns ← i.columns.fields.mapM fun f => do
    let sel := IR.Selector.lower f.source
    let [field] := sel.leaf | throw "expected direct selection"
    unless sel.steps.isEmpty do throw "expected flat input"
    return (f.label, field)
  return ⟨i.name, fields, nullable, key, columns⟩

/-- Resolve typed paths and check every input and output name before export. -/
def Mapping.lower (m : Mapping s) : Except String Wire.RootedSpec := do
  if m.id.isEmpty || m.source.isEmpty || m.revision == 0 || m.revision >= 2^53 then
    throw "invalid mapping identity"
  let root ← lowerInput m.root
  let lookups ← m.lookups.mapM fun l => do
    let key ← direct l.via
    if key == root.key then throw "expected a distinct foreign key"
    return Wire.MappingLookup.mk l.name key (← lowerInput l.input)
  let children ← m.children.mapM fun c => do
    let input ← lowerInput c.input
    let owner ← direct c.owner
    if input.nullable.contains owner then throw "nullable child owner"
    return Wire.MappingChildren.mk c.label owner (← direct c.sequence) input
  let inputs := root.name :: (lookups.map (·.input.name) ++ children.map (·.input.name))
  let outputs := root.columns.map Prod.fst ++ (lookups.flatMap (·.input.columns.map Prod.fst)) ++
    children.map (·.label)
  for names in [inputs, outputs, lookups.map (·.relationship)] do
    if names.contains "" || names.eraseDups != names then throw "empty or duplicate mapping label"
  return ⟨⟨m.id, m.revision⟩, m.source, root, lookups, children⟩

/-- Emit a checked rooted snapshot for packaging by the SDK. -/
def Mapping.exportModel (m : Mapping s) : IO Unit := do
  IO.println (Lean.toJson (← IO.ofExcept m.lower)).compress

end Cohesive.Rooted
