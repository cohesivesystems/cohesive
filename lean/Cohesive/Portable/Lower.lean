import Cohesive.Portable.EntityJson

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

/-- Use the command binding format for workflow inputs. Omit the extension
for plain shapes so existing workflow artifacts retain their wire layout. -/
def lowerWorkflowRefinements (input : IR.SchemaDefinition) : Except String (List (String × Json)) := do
  if input.fields.isEmpty then return []
  let refs ← Wire.refinements ⟨.nil, []⟩ input
  return [("refinements", refs)]

/-- Project a checked point read into the current transport. -/
def IR.PointRead.lower {root : Entity s} (q : IR.PointRead root) : Except String Json := do
  let (d, _) ← q.definition.run {}
  Wire.readDefinition d

-- Keep entity-owned and operation-owned members separate throughout export.
-- Only the standalone compatibility view combines them into one object.
private def application (app : TransitionModel s c e o) :
    Lower (List (String × Json) × List (String × Json)) := do
  let entity ← IR.entityState app.entity app.invariant app.seeds
  let definition ← IR.Transition.lower app.entity app.input app.action
  let shared ← Wire.entityState entity app.repository
  let version ← wireVersion definition app.action
  let operation := [("source", Json.str app.source), ("operation", .str app.operation)] ++
    (← Wire.transition definition version)
  if definition.observation.fields.isEmpty && definition.input.fields.isEmpty then return (shared, operation)
  let constraints ← ofExcept (Wire.refinements definition.observation definition.input)
  return (shared, ("refinements", constraints) :: operation)

/-- Emit registered enums in stable ID order. -/
def Wire.enumCatalog (catalog : Catalog) : Json :=
  toJson (catalog.toList.map fun (_, e) =>
    Json.mkObj [("id", .str e.id), ("revision", toJson e.revision), ("cases", toJson e.cases)])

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
