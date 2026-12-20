import Cohesive.Relations.Rooted
import Cohesive.Portable.Flow

/-!
# Offline schema mappings over one catalog snapshot

A migration materializes complete destination extents from a finite
source catalog. The same relation can serve ordinary nullable reads. Here
every projected path is required and a single gap invalidates the cut.
-/
namespace Cohesive
open Portable

namespace Portable.Wire

/-- How the selected target key relates to source roots. -/
inductive MigrationIdentity where
  /-- Each root keeps its own key, possibly under a different label. -/
  | preserve
  /-- Take a projected text value. Equal keys must agree on the entire row. -/
  | derive
  deriving Lean.ToJson, BEq

/-- The logical mapping is independent of placement, page size and run. -/
structure SchemaMapping where
  /-- Exact revision of the source catalog. -/
  sourceSchema : IR.Ref
  /-- Exact destination extent revision. -/
  targetSchema : IR.Ref
  /-- Complete destination layout, with no nullable columns. -/
  fields : Layout
  /-- Projected destination identity. -/
  key : String
  /-- Explicit permission to regroup roots by their projected key. -/
  identity : MigrationIdentity
  /-- The existing projection IR carries the mapping ID, revision and location. -/
  projection : RootedSpec
  deriving Lean.ToJson

/-- One offline realization. Table and database credentials stay in the host. -/
structure MigrationSpec where
  /-- Cross-store meaning, including the pinned schemas. -/
  mappings : List SchemaMapping
  /-- Exactly one PostgreSQL resource for a repeatable source snapshot. -/
  postgres : List Placement.RootedTable
  /-- MongoDB resource supplying isolated candidate collections. -/
  mongo : String
  /-- Maximum number of acknowledged documents between checkpoints. -/
  pageSize : Nat
  deriving Lean.ToJson

/-- The immutable observations a checkpoint must still describe on resume. -/
structure MigrationPin where
  /-- Semantic mapping fingerprint, independent of placement and source location. -/
  mapping : String
  /-- Digest of the complete bound artifact. -/
  plan : String
  /-- Canonical contents of all acquired source inputs, including unused rows. -/
  cut : String
  /-- Digest of the complete keyed output. -/
  projection : String
  /-- Total distinct destination rows across all extents. -/
  documents : Nat
  /-- Checkpoint interval for this plan. -/
  pageSize : Nat
  deriving Lean.ToJson

/-- Candidate progress. Verification applies to this observation only.
It grants no right to publish or transfer authority. -/
structure MigrationStatus where
  /-- Opaque identity of one private generation. -/
  generation : String
  /-- Cut and plan the candidate must reproduce. -/
  pin : MigrationPin
  /-- Number of rows acknowledged at a durable page boundary. -/
  completed : Nat
  /-- Full candidate readback matched on this call. -/
  verified : Bool
  deriving Lean.ToJson

end Portable.Wire

/-- One required result per root. The target shape is declared independently
of any optional fields produced by the source relation. -/
structure Migration (db result target : Shape) where
  /-- Stable mapping identity and revision. -/
  id : IR.Ref
  /-- Location of the authored declaration. -/
  source : String
  /-- Source catalog identity, covering every lookup. -/
  sourceSchema : IR.Ref
  /-- Destination contract identity. -/
  targetSchema : IR.Ref
  /-- Unfiltered relation over a complete source observation. -/
  projection : Rooted.Relation db result
  /-- Projected text field that identifies the destination row. -/
  key : Path target text
  /-- Regrouping requires an explicit choice. -/
  identity : Wire.MigrationIdentity := .preserve

namespace Migration
variable (m : Migration db result target)

-- Only child keys have a local scope. Lookups always use global keys.
private def inputs (q : Wire.RootedSpec) : List (Wire.MappingSource × Option String) :=
  let lookups := fun (edges : Option (List Wire.MappingLookup)) =>
    (edges.getD []).map fun edge => (edge.input, none)
  (q.root, none) :: (lookups q.optional? ++ q.children.flatMap fun c =>
    (c.input, some c.owner) :: lookups c.optional?)

private def columns (root : Wire.MappingSource) (edges : Option (List Wire.MappingLookup)) :
    Except String Wire.Layout := do
  let mut projected := []
  for input in root :: (edges.getD []).map (·.input) do
    for (label, column) in input.columns do
      let some kind := input.fields.lookup column | throw s!"missing column {column}"
      projected := (label, kind) :: projected
  return projected

private def coverage (fields projected : Wire.Layout) : Except String Unit := do
  unless fields.length == projected.length && fields.all (fun (name, kind) =>
    !name.startsWith "$" && !name.contains '.' && !name.contains '\x00' &&
    projected.lookup name == some kind) do throw "migration must supply every destination field exactly"

/-- Check required joins and nested fields against the independently declared target. -/
def lower : Except String Wire.SchemaMapping := do
  for ref in [m.id, m.sourceSchema, m.targetSchema] do
    unless Flow.validRef ref do throw s!"invalid migration reference {ref.id}"
  let plan ← m.projection.mapping m.id.id m.id.revision m.source
  let q ← plan.lower
  let some key := m.key.directName | throw "expected direct target identity"
  if m.identity == .preserve && q.root.columns.lookup key != some q.root.key then
    throw "migration must preserve root identity"
  let (fields, enums) ← (Wire.fields true target).run {}
  unless enums.isEmpty do throw "expected primitive destination fields"
  let (catalog, _) ← (Wire.fields true db).run {}
  for (i, _) in inputs q do
    unless i.nullable.isEmpty && catalog.lookup i.name == some (.collection i.fields) do
      throw s!"incompatible migration input {i.name}"
  let mut projected ← columns q.root q.optional?
  for c in q.children do
    let some (.collection items) := fields.lookup c.label | throw s!"expected collection {c.label}"
    unless c.input.columns.any (·.2 == c.input.key) do throw s!"{c.label}: missing child identity"
    coverage items (← columns c.input c.optional?)
    projected := (c.label, .collection items) :: projected
  coverage fields projected
  return ⟨m.sourceSchema, m.targetSchema, fields, key, m.identity, q⟩

/-- Package differently shaped results while retaining their common typed source. -/
structure Extent (db : Shape) where
  /-- Actual projection shape, possibly with nullable lookups. -/
  result : Shape
  /-- Required destination shape. -/
  target : Shape
  /-- Mapping with typed projection and destination identity. -/
  mapping : Migration db result target

/-- Include this mapping in a single preflight and checkpoint domain. -/
def extent : Extent db := ⟨result, target, m⟩

private def lowerAll (extents : List (Extent db)) : Except String (List Wire.SchemaMapping) := do
  let first :: _ := extents | throw "missing destination extent"
  let mut mappings := #[]
  let mut sources := []
  for e in extents do
    let spec ← e.mapping.lower
    unless spec.sourceSchema == first.mapping.sourceSchema do throw "mixed source revisions"
    if mappings.any (fun (s : Wire.SchemaMapping) =>
        s.targetSchema.id == spec.targetSchema.id || s.projection.target.id == spec.projection.target.id) then
      throw "duplicate migration or destination"
    for (input, owner) in inputs spec.projection do
      let scope := (input.key, owner)
      if let some prior := sources.lookup input.name then
        unless prior == scope do throw s!"conflicting identity for {input.name}"
      else
        sources := (input.name, scope) :: sources
    mappings := mappings.push spec
  let (catalog, _) ← (Wire.fields true db).run {}
  unless catalog.length == sources.length do throw "expected precisely the projected source collections"
  return mappings.toList

open InteractionGraph in
/-- One shared snapshot output supplies all destination computations. -/
def interactionsAll (extents : List (Extent db)) : Except String (Array Computation × Array Flow) := do
  let _ ← lowerAll extents
  let first :: _ := extents | throw "missing destination extent"
  let scope := first.mapping.sourceSchema
  let origin := Node.operator scope
  let payload := some (Contract.object db)
  let boundary := Boundary.snapshot origin
  let mut nodes : Array Computation := #[{ node := origin, outputs := #[{ boundary, payload }] }]
  let mut demands : Array Flow.Declaration := #[]
  for e in extents do
    let sink := Node.materialization e.mapping.id
    nodes := nodes.push {
      node := sink, inputs := #[{ boundary, payload }],
      outputs := #[{ boundary := .result sink, payload := some (.collection e.target) }] }
    demands := demands.push {
      target := e.mapping.id, origin, destination := sink,
      requires := { delivery := .atLeastOnce }, location := e.mapping.source }
  let flows ← (Flow.link scope nodes demands.toList).mapError (Lean.toJson · |>.compress)
  return (nodes, flows)

/-- Inspect the snapshot flow for a single complete destination. -/
def interactions := interactionsAll [m.extent]

-- Ordinary relation reads ignore unowned children. A migration also owes
-- complete source key validation, even on inputs reached by zero roots.
private def evaluate (spec : Wire.SchemaMapping) (catalog : Lean.Json) (snapshot : Record db) :
    Except String (List (Record target)) := do
  let mut roots : Std.HashSet String := {}
  for (input, owner) in inputs spec.projection do
    let mut seen : Std.HashSet (String × String) := {}
    for item in ← (← catalog.getObjVal? input.name).getArr? do
      let id ← (← item.getObjVal? input.key).getStr?
      let parent ← match owner with
        | none => pure ""
        | some field => do
          let key ← (← item.getObjVal? field).getStr?
          unless roots.contains key do throw s!"{input.name}: unknown owner {key}"
          pure key
      if id.trimAscii.isEmpty || seen.contains (parent, id) then throw s!"{input.name}: invalid or duplicate key"
      seen := seen.insert (parent, id)
      if input.name == spec.projection.root.name then roots := roots.insert id
  let mut distinct : Std.HashMap String Lean.Json := {}
  let mut rows := #[]
  for row in ← m.projection.eval snapshot do
    let value := encode result row
    let item ← decode target value
    let key := m.key.read item
    if key.trimAscii.isEmpty then throw s!"{m.targetSchema.id}: blank destination key"
    if let some prior := distinct[key]? then
      unless prior == value do throw s!"{m.targetSchema.id}: conflicting identity {key}"
    else
      distinct := distinct.insert key value
      rows := rows.push item
  return rows.toList

/-- Require every join and compare full rows before coalescing a derived key. -/
def eval (snapshot : Record db) : Except String (List (Record target)) := do
  evaluate m (← m.lower) (encode db snapshot) snapshot

/-- Reference result by destination ID. A failure discards the whole observation. -/
def evalAll (extents : List (Extent db)) (snapshot : Record db) : Except String Lean.Json := do
  let specs ← lowerAll extents
  let catalog := encode db snapshot
  return Lean.Json.mkObj (← (extents.zip specs).mapM fun (e, spec) => do
    let rows ← evaluate e.mapping spec catalog snapshot
    return (e.mapping.targetSchema.id, encodeValue (.collection e.target) rows))

/-- Bind the union of source inputs once, at one repeatable source. -/
def realizeAll (extents : List (Extent db)) (tables : List Wire.Placement.RootedTable)
    (mongo : String) (pageSize := 100) : Except String Wire.MigrationSpec := do
  let mappings ← lowerAll extents
  let names := (mappings.flatMap fun s => (inputs s.projection).map (·.1.name)).eraseDups
  let t :: _ := tables | throw "missing migration tables"
  unless tables.length == names.length && names.all (fun name => tables.any (·.input == name)) &&
      tables.all (fun x => x.domain == t.domain && x.ordinal?.isNone) do
    throw "expected complete migration inputs at one source"
  if !Get.validPartition t.domain || !Get.validPartition mongo || t.domain == mongo ||
      pageSize == 0 || pageSize > 100 then throw "invalid migration placement or page size"
  return ⟨mappings, tables, mongo, pageSize⟩

/-- Singleton form of the shared migration planner. -/
def realize (tables : List Wire.Placement.RootedTable) (mongo : String) (pageSize := 100) :=
  realizeAll [m.extent] tables mongo pageSize

end Migration
end Cohesive
