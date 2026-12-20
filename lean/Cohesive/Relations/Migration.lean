import Cohesive.Relations.Rooted
import Cohesive.Portable.Flow

/-!
# Offline, identity-preserving schema mappings

A migration materializes one complete destination extent from a finite
source catalog. The same relation can serve ordinary nullable reads. Here
every projected path is required and a single gap invalidates the cut.
-/
namespace Cohesive
open Portable

namespace Portable.Wire

/-- The logical mapping is independent of placement, page size and run. -/
structure SchemaMapping where
  /-- Exact revision of the source catalog. -/
  sourceSchema : IR.Ref
  /-- Exact destination extent revision. -/
  targetSchema : IR.Ref
  /-- Complete destination layout, with no nullable columns. -/
  fields : Layout
  /-- Result column that preserves the root identity. -/
  key : String
  /-- The existing projection IR carries the mapping ID, revision and location. -/
  projection : RootedSpec
  deriving Lean.ToJson

/-- One offline realization. Table and database credentials stay in the host. -/
structure MigrationSpec where
  /-- Cross-store meaning, including the pinned schemas. -/
  mapping : SchemaMapping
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
  /-- Total source roots in this cut. -/
  roots : Nat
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
  /-- Identity-preserving relation over a complete source observation. -/
  projection : Rooted.Relation db result
  /-- Text identity in the target, potentially renamed. -/
  key : Path target text

namespace Migration
variable (m : Migration db result target)

/-- Lower only flat, total, unfiltered projections. No implicit coercions,
dropped columns, new identifiers or unverified defaults. -/
def lower : Except String Wire.SchemaMapping := do
  for ref in [m.id, m.sourceSchema, m.targetSchema] do
    unless Flow.validRef ref do throw s!"invalid migration reference {ref.id}"
  let plan ← m.projection.mapping m.id.id m.id.revision m.source
  let q ← plan.lower
  let some key := m.key.directName | throw "expected direct target identity"
  unless q.root.columns.lookup key == some q.root.key do throw "migration must preserve root identity"
  unless q.children.isEmpty && q.root.nullable.isEmpty do throw "expected flat required source fields"
  let (fields, enums) ← (Wire.fields false target).run {}
  unless enums.isEmpty do throw "expected primitive destination fields"
  let inputs := q.root :: (q.optional?.getD []).map (·.input)
  let (catalog, _) ← (Wire.fields true db).run {}
  unless catalog.length == inputs.length && inputs.all (fun i =>
      catalog.lookup i.name == some (.collection i.fields)) do
    throw "expected precisely the projected source collections"
  let mut projected : Wire.Layout := []
  for input in inputs do
    for (label, column) in input.columns do
      let some kind := input.fields.lookup column | throw s!"missing column {column}"
      projected := (label, kind) :: projected
  unless fields.length == projected.length && fields.all (fun (name, kind) =>
    !name.startsWith "$" && !name.contains '.' && !name.contains '\x00' &&
    projected.lookup name == some kind) do throw "migration must supply every destination field exactly"
  return ⟨m.sourceSchema, m.targetSchema, fields, key, q⟩

open InteractionGraph in
/-- Derive one snapshot flow for the entire catalog. A materialization
consumes one consistent observation, never independent deliveries per
table. Its result is the complete target extent. This is a demand for
inspection. The caller still owes retries and independent verification. -/
def interactions : Except String (Array Computation × Array Flow) := do
  let _ ← m.lower
  let origin := Node.operator m.sourceSchema
  let sink := Node.materialization m.id
  let payload := some (Contract.object db)
  let boundary := Boundary.snapshot origin
  let nodes : Array Computation := #[
    { node := origin, outputs := #[{ boundary, payload }] },
    { node := sink, inputs := #[{ boundary, payload }],
      outputs := #[{ boundary := .result sink, payload := some (.collection target) }] }]
  let demand : Flow.Declaration := {
    target := m.id, origin, destination := sink, requires := { delivery := .atLeastOnce },
    location := m.source }
  let flows ← (Flow.link m.id nodes [demand]).mapError (Lean.toJson · |>.compress)
  return (nodes, flows)

/-- Reference interpretation over typed rows. Decoding against the required
target turns every unresolved lookup into an error before returning any rows. -/
def eval (snapshot : Record db) : Except String (List (Record target)) := do
  let spec ← m.lower
  -- Nullable navigation only visits referenced rows. A migration cut
  -- additionally requires complete keyed extents, even with zero roots.
  let catalog := encode db snapshot
  for input in spec.projection.root :: (spec.projection.optional?.getD []).map (·.input) do
    let mut seen : Std.HashSet String := {}
    for item in ← (← catalog.getObjVal? input.name).getArr? do
      let id ← (← item.getObjVal? input.key).getStr?
      if id.trimAscii.isEmpty || seen.contains id then throw s!"{input.name}: invalid or duplicate key"
      seen := seen.insert id
  let rows ← m.projection.eval snapshot
  rows.mapM fun row => decode target (encode result row)

/-- Bind a complete read of all used extents and a separate shadow destination.
Physical column aliases and provider limits are checked again by the host. -/
def realize (tables : List Wire.Placement.RootedTable) (mongo : String) (pageSize := 100) :
    Except String Wire.MigrationSpec := do
  let mapping ← m.lower
  let q := mapping.projection
  let inputs := q.root.name :: (q.optional?.getD []).map (·.input.name)
  let t :: _ := tables | throw "missing migration tables"
  unless tables.length == inputs.length && inputs.all (fun name => tables.any (·.input == name)) &&
      tables.all (fun x => x.domain == t.domain && x.ordinal?.isNone) do
    throw "expected complete migration inputs at one source"
  if !Get.validPartition t.domain || !Get.validPartition mongo || t.domain == mongo ||
      pageSize == 0 || pageSize > 100 then throw "invalid migration placement or page size"
  return ⟨mapping, tables, mongo, pageSize⟩

end Migration
end Cohesive
