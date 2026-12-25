import Cohesive.Portable.RuntimeWire
import Cohesive.Model.Json
import Cohesive.Portable.SchemaWire
import Cohesive.Relations.RootedProjection
import Cohesive.Portable.PlacementWire
import Cohesive.Portable.Navigation
import Cohesive.Portable.Application

/-!
# Rooted snapshot projections

One output per root in source order. Required relationships must resolve
every present key. Optional lookups on roots and children return null on
absence. Each child identity is local to its owner.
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
  /-- Column of the referring row holding the target key. -/
  foreignKey : String
  /-- Matching row supplies these columns. -/
  input : MappingSource
  /-- Optional invocation argument and exact text field on the target. -/
  whereEq? : Option (String × String) := none
  /-- Earlier optional input supplying this reference. Omission starts at the local row. -/
  parent? : Option String := none
  deriving Lean.ToJson

/-- A collection ordered by optional numeric sequence then ordinal child ID. -/
structure MappingChildren where
  /-- Name of the output array. -/
  label : String
  /-- Child column referencing the root key. -/
  owner : String
  /-- Optional ascending signed integer field. -/
  sequence? : Option String
  /-- Source of projected child rows. -/
  input : MappingSource
  /-- Optional child-to-one edges. Absent targets supply null for each selected column. -/
  optional? : Option (List MappingLookup) := none
  deriving Lean.ToJson

/-- Physical source binding. Unrenamed fields keep their logical names.
Only the live SQLite root requires a physical ordinal. -/
structure Placement.RootedTable where
  /-- Logical input bag. -/
  input : String
  /-- Host resource name, never a file path. -/
  domain : String
  /-- Table in SQLite main, PostgreSQL public or a named MongoDB collection. -/
  table : String
  /-- Logical to physical column overrides. -/
  rename : List (String × String) := []
  /-- Unique integer driver position for live SQLite reads. -/
  ordinal? : Option String := none
  deriving Lean.ToJson

/-- One complete statement per SQLite resource. -/
structure Placement.RootedSqlite where
  /-- Independent observations require explicit opt-in. -/
  consistency : Placement.Consistency := .singleSnapshot
  /-- Exactly one table per named input. -/
  tables : List Placement.RootedTable
  deriving Lean.ToJson

/-- Public client error chosen by the API author. -/
structure PageError where
  /-- HTTP client error status. -/
  status : Nat
  /-- Stable machine-readable code. -/
  code : String
  deriving Lean.ToJson

/-- Public spelling of a page position. Omission retains the original offset contract. -/
inductive PagePosition where
  /-- Skip a number of matches. -/
  | skip : String → PagePosition
  /-- One-based page number, converted to a checked offset. -/
  | pageNumber : String → PagePosition
  /-- Resume after an authenticated root ordinal. -/
  | cursor : String → PagePosition
  deriving Lean.ToJson

/-- A GET collection. The mapping supplies optional text parameters and their
comparison semantics. Offset counts matches in root order. -/
structure HttpPage where
  /-- Literal absolute path without a trailing slash. -/
  path : String
  /-- Name of the zero-based offset parameter. -/
  offset : String := "offset"
  /-- Alternative to the offset parameter. Use the default offset name when supplied. -/
  position? : Option PagePosition := none
  /-- Override the query error for malformed or mismatched cursors. -/
  invalidCursor? : Option PageError := none
  /-- Name of the positive result count parameter. -/
  pageSize : String := "pageSize"
  /-- Size when the count is omitted. -/
  defaultSize : Nat := 20
  /-- Inclusive upper bound for the count. -/
  maxSize : Nat := 100
  /-- Inclusive upper bound for the offset. -/
  maxOffset : Nat := 2147483647
  /-- Malformed or repeated scalar parameter. -/
  invalidQuery : PageError
  /-- Optional specialization for the count parameter only. -/
  invalidPageSize? : Option PageError := none
  /-- A required lookup failed anywhere in the snapshot. -/
  missingRelation : PageError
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
  /-- An optional realization for live execution. -/
  sqlite? : Option Placement.RootedSqlite := none
  /-- Optional GET endpoint over the deployed mapping. -/
  page? : Option HttpPage := none
  /-- A missing target supplies null, including when this relation is the driver. -/
  optional? : Option (List MappingLookup) := none
  deriving Lean.ToJson

/-- Catalog inputs and their local identity scopes. Only children have an owner. -/
def RootedSpec.sources (q : RootedSpec) : List (MappingSource × Option String) :=
  let lookups := fun (edges : Option (List MappingLookup)) =>
    (edges.getD []).map fun edge => (edge.input, none)
  (q.root, none) :: (lookups (some q.lookups) ++ lookups q.optional? ++ q.children.flatMap fun c =>
    (c.input, some c.owner) :: lookups c.optional?)

/-- Reverse membership persisted for paths without a qualified source route. -/
inductive Placement.ReverseStorage where
  /-- One ordered row per distinct request and owner. -/
  | edges
  /-- One indexed set of requests per owner. -/
  | grouped
  deriving Lean.ToJson, BEq

/-- Explicit operator evidence required to rely on current owners.
A delayed move can leave the old owner stale until its change arrives. -/
inductive Placement.OwnerDelivery where
  /-- Every committed owner and intermediate change is retried until applied.
  Moves include both images, including the prior owner. -/
  | reliableBothImages
  deriving Lean.ToJson

/-- PostgreSQL resolves each eligible path against deployed indexes before
the first page. The chosen routes remain fixed for that generation. -/
structure Placement.Dependencies where
  /-- Stored strategy for every path without an eligible source index. -/
  storage : ReverseStorage := .edges
  /-- Omission disallows current-owner routing regardless of available indexes. -/
  delivery? : Option OwnerDelivery := none
  deriving Lean.ToJson

/-- Pack incoming requests by root, retaining missing targets. -/
def Placement.Dependencies.grouped : Dependencies := { storage := .grouped }

/-- Prefer indexed current owners where possible, preserving stored memberships elsewhere. -/
def Placement.Dependencies.indexed (delivery : OwnerDelivery)
    (fallback : ReverseStorage := .edges) : Dependencies :=
  { storage := fallback, delivery? := some delivery }

/-- A complete rebuild into PostgreSQL. The mapping owns identity and grouping.
Page size is an execution choice within the declared limit. Each child input
gets a separate row budget per page, independent of the root count. -/
structure RootedBackfill where
  /-- Unplaced document projection. -/
  mapping : RootedSpec
  /-- Tables in the same resource as the published generation. -/
  tables : List Placement.RootedTable
  /-- Maximum roots per acquisition page. One change may span two pages. -/
  maxRoots : Nat
  /-- Maximum rows from each related input before the page fails. -/
  sourceRows : Nat
  /-- Keyed MongoDB sources for optional edges, separate from publication. -/
  mongo? : Option (List Placement.RootedTable) := none
  /-- Absent for the default ordered reverse index, preserving legacy revisions. -/
  dependencies? : Option Placement.Dependencies := none
  /-- Maximum independent providers in flight. PostgreSQL counts once.
  Omission serializes providers. Each input keeps its own row budget. -/
  concurrentReads? : Option Nat := none
  deriving Lean.ToJson

/-- A single keyed edit. The key selects the target and never participates
in SET. Only the projection labels name writable logical columns. -/
structure UpdateSpec where
  /-- Exact operation identity. -/
  target : IR.Ref
  /-- Authoring location. -/
  source : String
  /-- One complete request with typed key, nullability and assignments. -/
  edit : MappingSource
  /-- Placement of the key and assignment labels, without an ordinal. -/
  sqlite : Placement.RootedTable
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
  via : TextReference s
  /-- Target lookup and projection. -/
  input : Input row
  /-- A missing or null argument admits every row. A supplied string requires
  an exact match after all mandatory references have been checked. -/
  whereEq? : Option (String × Path row text) := none

/-- A named nullable scalar with the full typed traversal that supplies it. -/
structure Selection (s : Shape) where
  /-- Catalog inferred from the authored relation. -/
  {db : Shape}
  /-- Final primitive type before null propagation. -/
  {kind : Scalar}
  /-- Public field in the driver or child record. -/
  label : String
  /-- Each matched intermediate supplies the next reference. -/
  path : LookupPath db s kind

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
  /-- Optional primary sort key. Ties and omission use the child identity. -/
  sequence : Option (Path row integer)
  /-- Optional projections preserve each child occurrence. -/
  optional : List (Selection row) := []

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
  /-- Optional scalar lookups on the driver itself. -/
  optional : List (Selection s) := []

private def direct (p : Path s k) : Except String String :=
  match p.directName with
  | some name => .ok name
  | none => .error "expected a direct mapping column"

/- The existing Rust rooted profile is a specialization. Recognize it
structurally after elaboration. Never erase a predicate or an expression
to force a projection into this profile. -/
private def ownerKey (key : Path s text) (condition : Expr s l flag) :
    Except String (Path l text) := do
  let (root, owner) ← match condition with
    | .eq (k := .text) (.left root) (.right owner)
    | .eq (k := .text) (.right owner) (.left root) => pure (root, owner)
    | _ => throw "expected a text owner equality"
  unless root.segments == key.segments do throw "owner must match the driver key"
  return owner

private def mappingFields {s parent db : Shape} (key : Path s text) (ownerLabel : Option String) :
    {out : Shape} → ChildProjection s parent db out →
    Except String (List (ProjectedField s) × List (Selection s) × List Children)
  | .nil, .nil => pure ([], [], [])
  | .field label (.scalar _) _, .cons (.value (.left p)) rest => do
    let (columns, links, children) ← mappingFields key ownerLabel rest
    return (⟨label, .field p⟩ :: columns, links, children)
  | .field label (.nullable _) _, .cons (.optional path) rest => do
    let (columns, links, children) ← mappingFields key ownerLabel rest
    return (columns, { label, path } :: links, children)
  | .field label (.collection _) _, .cons (.keyed rel id condition seq proj) rest => do
    if let some outer := ownerLabel then
      throw s!"{outer}.{label}: rooted execution supports one collection level"
    let owner ← (ownerKey key condition).mapError fun reason => s!"{label}: {reason}"
    let name ← direct rel
    let (fields, optional, _) ← mappingFields id (some label) proj
    let (columns, links, children) ← mappingFields key ownerLabel rest
    let input := { name, key := id, columns := ⟨fields⟩ : Input _ }
    return (columns, links, ⟨label, input, owner, seq, optional⟩ :: children)
  | .field label _ _, _ => throw s!"{label}: expected a direct column, optional lookup or keyed collect"
termination_by structural _ proj => proj

/-- Specialize a typed relation for snapshot reads, SQLite or PostgreSQL
publication. The derived mapping keeps its root identity and all child keys. -/
def Relation.mapping (q : Relation db result) (id : String) (revision : Nat) (source : String) :
    Except String (Mapping q.row) := do
  let (fields, optional, children) ← mappingFields q.key none (ChildProjection.ofFields q.projection)
  let name ← direct q.root
  return { id, revision, source, root := { name, key := q.key, columns := ⟨fields⟩ }, optional, children }

/-- A complete image on each applicable side of a committed source change.
Images identify work. Projection always reads current rows. -/
inductive Change (row : Shape) where
  /-- Newly present row. -/
  | insert (after : Record row)
  /-- Previous and current row, including both owners on a move. -/
  | update (before after : Record row)
  /-- Last known row before removal. -/
  | delete (before : Record row)

/-- Complete logical before and after images for both replay and stream observation. -/
def Change.images : Change row → Option (Record row) × Option (Record row)
  | .insert a => (none, some a)
  | .update b a => (some b, some a)
  | .delete b => (some b, none)

/-- Encode a delivery using logical field names, independent of storage aliases. -/
def Change.toWire (c : Change row) (source : Path db (.collection row)) :
    Except String Wire.Runtime.RootedChange := do
  let (b, a) := c.images
  return ⟨← direct source, b.map (encode row), a.map (encode row)⟩

private def Change.keys (c : Change row) (key owner : Path row text) :
    Except String (List String) := do
  let (b, a) := c.images
  let mut keys := []
  for image in b.toList ++ a.toList do
    let id := key.read image
    let root := owner.read image
    if id.isEmpty || root.isEmpty then throw "empty identity or owner"
    keys := root :: keys
  return keys.reverse.eraseDups

-- A change to any hop routes through that input's own reverse entries.
private def pathImpact (name : String) (c : Change row) :
    LookupPath db s k → Except String (Option Wire.Runtime.RootedImpact)
  | .field _ => pure none
  | .step (l := target) rel key _ rest => do
    if (← direct rel) != name then return ← pathImpact name c rest
    if h : target = row then
      let id : Path row text := h ▸ key
      return some ⟨← c.keys id id, some name⟩
    throw s!"{name}: lookup shape mismatch"

private def lookupImpact (edges : List (Selection parent)) (name : String) (c : Change row) :
    Except String (Option Wire.Runtime.RootedImpact) := do
  for edge in edges do
    if let some impact ← pathImpact name c edge.path then return some impact
  return none

/-- Route a delivery through a root identity, a collection owner or a
reverse lookup. Lookup identities are scoped to the named input. -/
def Mapping.impact (m : Mapping s) (source : Path db (.collection row)) (c : Change row) :
    Except String Wire.Runtime.RootedImpact := do
  let name ← direct source
  if name == m.root.name then
    if h : s = row then
      let key : Path row text := h ▸ m.root.key
      return ⟨← c.keys key key, none⟩
  if let some impact ← lookupImpact m.optional name c then return impact
  for child in m.children do
    if name == child.input.name then
      if h : child.row = row then
        return ⟨← c.keys (h ▸ child.input.key) (h ▸ child.owner), none⟩
    if let some impact ← lookupImpact child.optional name c then return impact
  throw s!"{name}: expected a mapped source with matching shape"

/-- Offline direct keys. Resolving a lookup needs the published generation. -/
def Mapping.affected (m : Mapping s) (source : Path db (.collection row)) (c : Change row) :
    Except String (List String) := do
  let impact ← m.impact source c
  if let some name := impact.lookup? then throw s!"{name}: reverse lookup requires publication"
  return impact.keys

/-- Resolve a flat, named projection for either a read or a relational write. -/
def directColumns (columns : RecordProjection s) : Except String (List (String × String)) := do
  columns.checkLabels []
  columns.fields.mapM fun f => do
    let sel := IR.Selector.lower f.source
    let [field] := sel.leaf | throw "expected direct selection"
    unless sel.steps.isEmpty do throw "expected flat input"
    return (f.label, field)

private def referenceField : TextReference s → Except String String
  | .required p => direct p
  | .nullable p => direct p

-- The wire layout stores nullability separately from the primitive kind.
private def snapshotShape : Shape → Shape × List String
  | .nil => (.nil, [])
  | .field name kind rest =>
    let (tail, nullable) := snapshotShape rest
    match kind with
    | .nullable .text => (.field name text tail, name :: nullable)
    | k => (.field name k tail, nullable)

private def lowerInput {s : Shape} (i : Input s) : Except String Wire.MappingSource := do
  let (shape, inferred) := snapshotShape s
  let (fields, enums) ← (Wire.fields false shape).run {}
  unless enums.isEmpty do throw "snapshot mappings require primitive fields"
  let key ← direct i.key
  let nullable := inferred ++ (← i.nullable.mapM direct)
  if i.name.isEmpty || nullable.contains key || nullable.eraseDups != nullable then
    throw s!"invalid source or nullability in {i.name}"
  let columns ← directColumns i.columns
  return ⟨i.name, fields, nullable, key, columns⟩

private def checkIdentity (id : String) (revision : Nat) (source : String) : Except String Unit := do
  if id.isEmpty || source.isEmpty || revision == 0 || revision >= 2^53 then
    throw "invalid mapping identity"

-- Emit prefixes before their consumers. Repeated paths through the same
-- input share one acquisition, even when the prefix contributes no column.
private def lowerPath (label : String) (parent : Option String) :
    LookupPath db s k → Except String (List Wire.MappingLookup)
  | .field _ => throw "optional lookup requires a target"
  | .step rel key via rest => do
    let name ← direct rel
    let columns ← match rest with
      | .field col => pure [ProjectedField.mk (output := .scalar _) label (.field col)]
      | _ => pure []
    let target ← lowerInput { name, key, columns := ⟨columns⟩ }
    unless target.nullable.isEmpty do throw s!"nullable lookup target {name}"
    let edge : Wire.MappingLookup := ⟨name, ← referenceField via, target, none, parent⟩
    match rest with
    | .field _ => return [edge]
    | .step .. => return edge :: (← lowerPath label (some name) rest)

private def lowerOptional (input : Wire.MappingSource) (links : List (Selection s)) :
    Except String (Option (List Wire.MappingLookup)) := do
  let mut edges : List Wire.MappingLookup := []
  let mut labels := input.columns.map Prod.fst
  for link in links do
    if link.label.isEmpty || labels.contains link.label then throw s!"invalid projection label {link.label}"
    labels := link.label :: labels
    for edge in ← lowerPath link.label none link.path do
      let target := edge.input
      if let some old := edges.find? (·.input.name == target.name) then
        unless old.foreignKey == edge.foreignKey && old.parent? == edge.parent? &&
            old.input.key == target.key && old.input.fields == target.fields do
          throw s!"conflicting lookup {target.name}"
        edges := edges.map fun e => if e.input.name == target.name then
          { e with input := { e.input with columns := e.input.columns ++ target.columns } } else e
      else
        edges := edges ++ [edge]
  return if edges.isEmpty then none else some edges

/-- Resolve typed paths and check every input and output name before export. -/
def Mapping.lower (m : Mapping s) : Except String Wire.RootedSpec := do
  checkIdentity m.id m.revision m.source
  let root ← lowerInput m.root
  let lookups ← m.lookups.mapM fun l => do
    let key ← referenceField l.via
    if key == root.key then throw "expected a distinct foreign key"
    let condition ← l.whereEq?.mapM fun (arg, path) => do
      return (arg, ← direct path)
    return Wire.MappingLookup.mk l.name key (← lowerInput l.input) condition none
  let children ← m.children.mapM fun c => do
    let input ← lowerInput c.input
    let owner ← direct c.owner
    if input.nullable.contains owner then throw "nullable child owner"
    return Wire.MappingChildren.mk c.label owner (← c.sequence.mapM direct) input (← lowerOptional input c.optional)
  let optional ← lowerOptional root m.optional
  let rootEdges := lookups ++ optional.getD []
  let inputs := root.name :: (rootEdges.map (·.input.name) ++ children.map (·.input.name) ++
    children.flatMap fun c => (c.optional?.getD []).map (·.input.name))
  let outputs := root.columns.map Prod.fst ++ (rootEdges.flatMap (·.input.columns.map Prod.fst)) ++
    children.map (·.label)
  let args := lookups.filterMap (fun l => l.whereEq?.map Prod.fst)
  for names in [inputs ++ args, outputs, rootEdges.map (·.relationship)] do
    if names.contains "" || names.eraseDups != names then throw "empty or duplicate mapping label"
  return ⟨⟨m.id, m.revision⟩, m.source, root, lookups, children, none, none, optional⟩

/-- Emit a checked rooted snapshot for packaging by the SDK. -/
def Mapping.exportModel (m : Mapping s) : IO Unit := do
  IO.println (Lean.toJson (← IO.ofExcept m.lower)).compress

/-- Read-only SQLite realization of a rooted mapping. Default to a single snapshot. -/
abbrev SqlitePlacement := Wire.Placement.RootedSqlite

/-- Bind a named input to a SQLite table. Physical names are validated
against the complete lowered mapping, including fields used only by filters. -/
def Input.sqlite (i : Input s) (domain table : String)
    (rename : List (String × String) := []) (ordinal : Option String := none) :
    Wire.Placement.RootedTable :=
  ⟨i.name, domain, table, rename, ordinal⟩

private def validName (s : String) : Bool :=
  !s.trimAscii.isEmpty && !s.contains '\x00'

/-- Publish a live mapping as a paged GET with named scalar parameters. -/
abbrev HttpPage := Wire.HttpPage

private def checkPage (p : HttpPage) (plan : Wire.RootedSpec) : Except String Unit := do
  unless Get.validPath (p.path ++ "/{id}") && !p.path.isEmpty &&
      !p.path.endsWith "/" && !p.path.contains "//" do throw "invalid collection path"
  let (name, cursor) := match p.position? with
    | none => (p.offset, false)
    | some (.skip n) | some (.pageNumber n) => (n, false)
    | some (.cursor n) => (n, true)
  if (p.position?.isSome && p.offset != "offset") || (cursor && p.maxOffset != 2147483647) then
    throw "unused offset settings"
  if p.invalidCursor?.isSome && !cursor then throw "unused cursor error"
  let names := name :: p.pageSize :: plan.lookups.filterMap (fun l => l.whereEq?.map Prod.fst)
  let folded := names.map String.toLower
  unless names.all Get.validPartition && folded.eraseDups == folded &&
      !(p.position?.isSome && folded.contains "offset") do
    throw "invalid or duplicate query parameter"
  unless 0 < p.defaultSize && p.defaultSize <= p.maxSize &&
      p.maxSize < 2^31 && p.maxOffset < 2^31 do throw "invalid page bounds"
  for e in p.invalidQuery :: p.missingRelation :: (p.invalidPageSize?.toList ++ p.invalidCursor?.toList) do
    unless 400 <= e.status && e.status < 500 && Get.validPartition e.code do
      throw "invalid page error"

private def checkTable (t : Wire.Placement.RootedTable) (name : String)
    (fields : List String) (ordinal : Bool) (maxBytes? : Option Nat := none) : Except String Unit := do
  unless validName t.domain && !t.domain.contains '=' && validName t.table do
    throw s!"invalid table binding for {name}"
  unless t.ordinal?.isSome == ordinal do
    throw "unexpected or missing driver ordinal"
  let aliases := t.rename.map Prod.fst
  if aliases.eraseDups != aliases || aliases.any (!fields.contains ·) then
    throw s!"invalid column aliases for {name}"
  let names := (fields.map fun n => (t.rename.lookup n).getD n) ++ t.ordinal?.toList
  let folded := names.map String.toLower
  if !names.all validName || folded.eraseDups != folded then
    throw s!"empty or colliding physical column in {name}"
  if let some limit := maxBytes? then
    if (t.table :: names).any (·.utf8ByteSize > limit) then
      throw s!"physical identifier too long for {name}"

/-- Check the shared acquisition and CDC column profile for an ordinary PostgreSQL table. -/
def checkPostgres (t : Wire.Placement.RootedTable) (i : Wire.MappingSource) : Except String Unit := do
  checkTable t i.name (i.fields.map Prod.fst) false (some 63)
  if i.fields.length > 50 then throw s!"too many PostgreSQL projection fields for {i.name}"

/-- Check direct BSON fields and the native document identity for reads and change streams. -/
def checkMongo (t : Wire.Placement.RootedTable) (i : Wire.MappingSource) : Except String Unit := do
  let fields := i.fields.map Prod.fst
  checkTable t i.name fields false
  let physical := fun n => (t.rename.lookup n).getD n
  if physical i.key != "_id" || t.table.contains '$' || t.table.startsWith "system." ||
      fields.any (fun n => (physical n).contains '.' || (physical n).startsWith "$") then
    throw s!"invalid MongoDB binding for {i.name}"

/-- Bind a source to a PostgreSQL table for a rooted rebuild. The root
must have a single text primary key. Child rows are selected by owner. -/
def Input.postgres (i : Input s) (domain table : String)
    (rename : List (String × String) := []) : Wire.Placement.RootedTable :=
  ⟨i.name, domain, table, rename, none⟩

/-- Bind a declared input of a typed relation to the same PostgreSQL table
profile as a snapshot mapping. The path identifies a collection in this
snapshot. The placement check enforces exact coverage of used inputs. -/
def Relation.postgres {item : Shape} (_ : Relation db result) (input : Path db (.collection item))
    (domain table : String) (rename : List (String × String) := [])
    (flat : input.directName.isSome := by decide) : Wire.Placement.RootedTable :=
  ⟨input.directName.get flat, domain, table, rename, none⟩

/-- Bind a keyed relation to a collection in a named MongoDB database.
The key must map to the native unique _id. -/
def Relation.mongo {item : Shape} (q : Relation db result) (input : Path db (.collection item))
    (domain collection : String) (rename : List (String × String) := [])
    (flat : input.directName.isSome := by decide) : Wire.Placement.RootedTable :=
  q.postgres input domain collection rename flat

/-- Bind roots and children in one PostgreSQL resource. Each optional
input uses either that resource or a named MongoDB collection. Inputs must
remain stable throughout the build. The caller supplies committed changes. -/
def Mapping.backfill (m : Mapping s) (tables : List Wire.Placement.RootedTable)
    (maxRoots sourceRows : Nat) (mongo : List Wire.Placement.RootedTable := [])
    (dependencies : Wire.Placement.Dependencies := {}) (concurrentReads : Nat := 1) : Except String Wire.RootedBackfill := do
  let plan ← m.lower
  unless plan.lookups.isEmpty do throw "backfill does not support required root lookups"
  unless 0 < maxRoots && maxRoots < 2^31 && 0 < sourceRows && sourceRows + 1 < 2^31 do
    throw "invalid backfill bounds"
  unless 0 < concurrentReads && concurrentReads < 2^32 do
    throw "invalid concurrent provider limit"
  let edges := plan.optional?.getD [] ++ plan.children.flatMap fun c => c.optional?.getD []
  let (remote, localEdges) := edges.partition fun e => mongo.any (·.input == e.input.name)
  unless remote.length == mongo.length do throw "unexpected MongoDB binding"
  let inputs := plan.root :: (plan.children.map (·.input) ++ localEdges.map (·.input))
  unless tables.length == inputs.length && (tables.map (·.domain)).eraseDups.length == 1 do
    throw "backfill requires one table per input in one PostgreSQL resource"
  for i in inputs do
    let some t := tables.find? (·.input == i.name) | throw s!"unbound input {i.name}"
    -- PostgreSQL identifiers are limited to 63 bytes. The SQL renderer
    -- builds each row with one key/value argument pair per field.
    checkPostgres t i
  for edge in remote do
    let i := edge.input
    let some t := mongo.find? (·.input == i.name) | throw s!"unbound lookup {i.name}"
    checkMongo t i
    if tables.any (·.domain == t.domain) then throw s!"invalid MongoDB binding for {i.name}"
  let policy := if dependencies.storage == .edges && dependencies.delivery?.isNone then none
    else some dependencies
  if policy.isSome && edges.isEmpty then throw "dependency strategy requires optional lookups"
  return ⟨plan, tables, maxRoots, sourceRows, if mongo.isEmpty then none else some mongo, policy,
    if concurrentReads == 1 then none else some concurrentReads⟩

/-- Export the checked projection and its bounded PostgreSQL realization. -/
def Mapping.exportBackfill (m : Mapping s) (tables : List Wire.Placement.RootedTable)
    (maxRoots sourceRows : Nat) (mongo : List Wire.Placement.RootedTable := [])
    (dependencies : Wire.Placement.Dependencies := {}) (concurrentReads : Nat := 1) : IO Unit := do
  IO.println (Lean.toJson (← IO.ofExcept (m.backfill tables maxRoots sourceRows mongo dependencies concurrentReads))).compress

/-- Update one existing row. Projected labels select the writable columns.
An explicit null clears a nullable column. Missing fields are invalid. -/
structure Update (s : Shape) where
  /-- Stable operation name. -/
  id : String
  /-- Positive semantic revision. -/
  revision : Nat
  /-- Lean source location. -/
  source : String
  /-- The input key is the predicate. Columns are simultaneous assignments. -/
  edit : Input s

/-- Resolve a keyed edit against a single table. Aliases apply to the key
and destination labels, independently of the incoming request spelling. -/
def Update.placeSqlite (u : Update s) (domain table : String)
    (rename : List (String × String) := []) : Except String Wire.UpdateSpec := do
  checkIdentity u.id u.revision u.source
  let edit ← lowerInput u.edit
  let labels := edit.columns.map Prod.fst
  if labels.isEmpty || labels.contains edit.key || labels.contains "" then
    throw "expected nonempty assignments distinct from the update key"
  let binding := u.edit.sqlite domain table rename
  checkTable binding edit.name (edit.key :: labels) false
  return ⟨⟨u.id, u.revision⟩, u.source, edit, binding⟩

/-- Export an update for the explicitly writable SQLite host. -/
def Update.exportSqlite (u : Update s) (domain table : String)
    (rename : List (String × String) := []) : IO Unit := do
  IO.println (Lean.toJson (← IO.ofExcept (u.placeSqlite domain table rename))).compress

/-- Verify coverage, distinct physical slots and snapshot feasibility.
A shared domain uses one statement even when its inputs are nonadjacent. -/
def Mapping.placeSqlite (m : Mapping s) (deployment : SqlitePlacement)
    (page? : Option HttpPage := none) : Except String Wire.RootedSpec := do
  let plan ← m.lower
  if plan.optional?.isSome || plan.children.any (·.optional?.isSome) then
    throw "SQLite has no optional scalar lookup placement"
  let inputs := plan.root :: (plan.lookups.map (·.input) ++ plan.children.map (·.input))
  let tables := deployment.tables
  unless tables.length == inputs.length do throw "expected one table per input"
  for i in inputs do
    let some t := tables.find? (·.input == i.name) | throw s!"unbound input {i.name}"
    checkTable t i.name (i.fields.map Prod.fst) (i.name == plan.root.name)
  if let .singleSnapshot := deployment.consistency then
    if (tables.map (·.domain)).eraseDups.length > 1 then
      throw "a single SQLite snapshot requires a single domain"
  if let some page := page? then checkPage page plan
  return { plan with sqlite? := some deployment, page? }

/-- Package the logical mapping with its checked SQLite realization. -/
def Mapping.exportSqlite (m : Mapping s) (deployment : SqlitePlacement)
    (page? : Option HttpPage := none) : IO Unit := do
  IO.println (Lean.toJson (← IO.ofExcept (m.placeSqlite deployment page?))).compress

end Cohesive.Rooted
