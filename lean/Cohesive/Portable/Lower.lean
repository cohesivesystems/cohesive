import Cohesive.Portable.TransitionJson

/-!
# Lowering to the portable wire format

Resolve typed paths to names and register each enum once. Keep field, guard and event
order, but sort catalogs by stable ID. The receiver resolves names to slots in its own
layout. A construct without a portable interpretation must fail here or during target
admission. This pass performs no solver calls and produces no verification marker.
-/

namespace Cohesive.Portable
open Lean (Json toJson)

open Wire
private abbrev Catalog := Std.TreeMap String EnumSchema
private def node (tag : String) (arg : Json) := Json.mkObj [(tag, arg)]
private def field (p : Path s k) := IR.direct p

/-- The local workflow profile accepts flat, non-enum scalar inputs.
Check the contract before linking, independently of document encoding. -/
def checkWorkflowInput : Shape → Except String Unit
  | .nil => pure ()
  | .field _ (.scalar (.enumeration _)) _ => throw "workflow enum input requires catalog support"
  | .field _ (.scalar _) tail => checkWorkflowInput tail
  | .field name _ _ => throw s!"{name}: workflow inputs require direct scalar fields"

/-- Ordered layout for both process documents and standalone schedules. -/
def lowerWorkflowInput (input : Shape) : Except String Json := do
  checkWorkflowInput input
  return toJson ((← (fields false input).run {}).1)

/-- Decode wire input to a total command before applying InputContract.validate. -/
def decodeCommand (contract : InputContract c) (raw : Json) : Except String (Record c.shape) := do
  let obj ← raw.getObj?
  let mut normalized := raw
  for d in contract.defaults do
    let (value, _) ← (IR.Transition.lowerDefault d).run {}
    let apply : Bool := match value.trigger with
      | .missing => obj[value.name]?.isNone
      | .nullValue => obj[value.name]? == some .null
    if apply then
      normalized := normalized.setObjVal! value.name (encodeScalar value.kind value.value)
  decode c.shape normalized

private def hasLists : Shape → Bool
  | .nil => false
  | .field _ (.collection _) _ => true
  | .field _ _ rest => hasLists rest

-- The wire version describes the current Rust reader's cumulative feature
-- sets. Only the overflow obligation comes from verification of the source.
private def wireVersion (d : IR.Transition.Definition) (action : Cohesive.Transition s c e o) :
    Lower Nat := do
  if (Arithmetic.safety action).isSome then return 7
  if d.outputs matches .closed .. then return 6
  if d.subject matches .declared .. then return 5
  if !d.observation.fields.isEmpty || !d.input.fields.isEmpty then return 4
  if hasLists d.input.shape || !d.rules.isEmpty || !d.defaults.isEmpty then return 3
  return if (← get).isEmpty then 1 else 2

private def lowerSpec (r : Refinement) : Json :=
  let bounds := match r.bounds with
    | .range lo hi _ => node "range" (toJson (lo, hi))
    | .length lo hi _ => node "length" (toJson (lo, hi))
  Json.mkObj [("id", .str r.id), ("revision", toJson r.revision), ("code", .str r.code),
    ("message", .str r.message), ("bounds", bounds)]

private def references (s : Schema) : Lower (List (String × String)) :=
  s.fields.mapM fun f => do pure (← field f.path, f.spec.id)

-- The IR stores each definition once. Bindings carry only the field and schema ID.
private def lowerRefinements (s c : Schema) : Lower Json := do
  let state ← ofExcept (registerRefinements {} s)
  let specs ← ofExcept (registerRefinements state c)
  return Json.mkObj [("schemas", toJson (specs.toList.map (lowerSpec ·.2))),
    ("state", toJson (← references s)), ("command", toJson (← references c))]

/-- Use the command binding format for workflow inputs. Omit the extension
for plain shapes so existing workflow artifacts retain their wire layout. -/
def lowerWorkflowRefinements (input : Schema) : Except String (List (String × Json)) := do
  if input.fields.isEmpty then return []
  let (refs, _) ← (lowerRefinements Shape.nil input).run {}
  return [("refinements", refs)]

/-- Exact entity identity, key selectors and scalar row layout. -/
def Wire.entitySpec (e : Entity s) : Lower Json := do
  return Json.mkObj [("id", .str e.id), ("revision", toJson e.revision),
    ("identity", .str (← field e.identity)), ("partition", .str (← field e.partition)),
    ("fields", toJson (← fields false s.shape))]

private def domain (root : Entity s) (refs : List (Reference root)) : Lower Json := do
  let mut entities : Std.TreeMap String Json := {}
  entities := entities.insert root.id (← entitySpec root)
  let mut links : Std.TreeMap String Json := {}
  for r in refs do
    let name ← field r.field
    let target := r.target
    unless r.targetSchema.fields.isEmpty do
      throw s!"{target.id}: refinements on reference targets are unsupported"
    let spec ← entitySpec target
    if let some previous := entities[target.id]? then
      unless previous == spec do throw s!"conflicting definitions for entity '{target.id}'"
    entities := entities.insert target.id spec
    if links.contains name then throw s!"duplicate reference on '{name}'"
    links := links.insert name (Json.mkObj [("field", .str name),
      ("target", .str target.id), ("revision", toJson target.revision)])
  return Json.mkObj [("entities", toJson (entities.toList.map Prod.snd)),
    ("references", toJson (links.toList.map Prod.snd))]

-- Store output names separately from source paths so a projection can rename a field.
-- Rust recovers the scalar type from the exact root revision when binding each slot.
private def columns : {t : Shape} → Projection (Path s) t → Lower (List (String × String))
  | .nil, .nil => pure []
  | .field name _ _, .cons p ps => do return (name, ← field p) :: (← columns ps)

/-- Lower the query independently of transport. Rebind its paths only against this root revision. -/
def IR.PointRead.lower {root : Entity s} (q : IR.PointRead root) : Except String Json := do
  let (cols, _) ← (columns q.project).run {}
  return Json.mkObj [("id", .str q.id), ("revision", toJson q.revision),
    ("target", .str root.id), ("targetRevision", toJson root.revision),
    ("columns", toJson cols)]

-- Keep entity-owned and operation-owned members separate throughout export.
-- Only the standalone compatibility view combines them into one object.
private def application (app : TransitionModel s c e o) :
    Lower (List (String × Json) × List (String × Json)) := do
  let invariant ← IR.Transition.invariant app.invariant
  let definition ← IR.Transition.lower app.entity app.input app.action
  let state ← match app.entity with
    | .external _ => do pure ("state", toJson (← fields false s.shape))
    | .declared root refs => do pure ("domain", ← domain root refs)
  let repository := match app.repository with
    | .atomicEntity => "atomicEntity"
    | .durableAtomicEntity => "durableAtomicEntity"
  let shared := [("entity", Json.str app.entity.id), ("repository", .str repository),
    state, ("invariant", Wire.invariant invariant),
    ("seeds", toJson ((app.seeds.map app.entity.seed).map fun (id, x) => (id, encode s.shape x)))]
  let version ← wireVersion definition app.action
  let operation := [("source", Json.str app.source), ("operation", .str app.operation)] ++
    (← Wire.transition definition version)
  if definition.observation.fields.isEmpty && definition.input.fields.isEmpty then return (shared, operation)
  let constraints ← lowerRefinements definition.observation definition.input
  return (shared, ("refinements", constraints) :: operation)

/-- Emit registered enums in stable ID order. -/
def Wire.enumCatalog (catalog : Catalog) : Json :=
  toJson (catalog.toList.map fun (_, e) =>
    Json.mkObj [("id", .str e.id), ("revision", toJson e.revision), ("cases", toJson e.cases)])

/-- Compare the full owning schema when linking projections and initializers.
Their compact wire encodings alone omit field types and refinements. -/
def lowerEntityContract (root : Entity s) : Except String Json := do
  let ((spec, refinements), catalog) ← (do
    pure (← entitySpec root, ← lowerRefinements s Shape.nil) : Lower (Json × Json)).run {}
  return Json.arr #[spec, refinements, enumCatalog catalog]

/-- Project shared entity members and one operation for the existing
application format. Only this boundary selects the legacy wire version. -/
def TransitionModel.lowerParts (app : TransitionModel s c e o) :
    Except String (List (String × Json) × List (String × Json)) := do
  let ((shared, operation), catalog) ← (application app).run {}
  if catalog.isEmpty then return (shared, operation)
  return (shared, ("enums", enumCatalog catalog) :: operation)

/-- Inspect a complete standalone JSON transition without running the solver.
Use `Command.lower` for a typed command independent of deployment. -/
def TransitionModel.lower (app : TransitionModel s c e o) : Except String Json := do
  let (state, operation) ← app.lowerParts
  return Json.mkObj (state ++ operation)

end Cohesive.Portable
