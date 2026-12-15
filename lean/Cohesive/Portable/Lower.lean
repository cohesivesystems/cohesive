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
/-- Ordered layout for both process documents and standalone schedules. -/
def lowerWorkflowInput (input : Shape) : Except String Layout := do
  checkWorkflowInput input
  return (← (fields false input).run {}).1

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
private def wireVersion (d : IR.Transition.Definition) (requiresArithmetic : Bool) : Lower Nat := do
  if requiresArithmetic then return 7
  if d.outputs matches .closed .. then return 6
  if d.subject matches .declared .. then return 5
  if !d.observation.fields.isEmpty || !d.input.fields.isEmpty then return 4
  if hasLists d.input.shape || !d.rules.isEmpty || !d.defaults.isEmpty then return 3
  return if (← get).isEmpty then 1 else 2

/-- Use the command binding format for workflow inputs. Omit the extension
for plain shapes so existing workflow artifacts retain their wire layout. -/
def lowerWorkflowRefinements (input : IR.SchemaDefinition) : Except String (Option Refinements) := do
  if input.fields.isEmpty then return none
  return some (← Wire.refinements ⟨.nil, []⟩ input)

/-- Project a checked point read into the current transport. -/
def IR.PointRead.lower {root : Cohesive.Entity s} (q : IR.PointRead root) : Except String Json := do
  let (d, _) ← q.definition.run {}
  return toJson (← Wire.readDefinition d)

/-- Emit registered enums in stable ID order. -/
def Wire.enumCatalog (catalog : Catalog) : Json :=
  toJson (catalog.toList.map Prod.snd)

/-- Project an operation in its exact enum closure. Proof evidence belongs
to publication and is never implied by encoding a definition. -/
def Wire.operation (source id : String) (definition : IR.Transition.Definition)
    (requiresArithmetic : Bool) (catalog : Std.TreeMap String EnumSchema) :
    Except String CommandFields := do
  let build : Lower CommandFields := do
    let version ← wireVersion definition requiresArithmetic
    let constraints ← if definition.observation.fields.isEmpty && definition.input.fields.isEmpty then
        pure none
      else some <$> ofExcept (Wire.refinements definition.observation definition.input)
    Wire.transition source id definition version constraints
  return (← build.run catalog).1

/-- Project shared entity members and one operation for the existing
application format. Only this boundary selects the legacy wire version. -/
def TransitionModel.lowerParts (app : TransitionModel s c e o) :
    Except String (SharedState × CommandFields) := do
  let (entity, enums) ← (IR.entityState app.entity app.invariant app.seeds).run {}
  let (definition, catalog) ← (IR.Transition.lower app.entity app.input app.action).run enums
  let (shared, _) ← (Wire.entityState entity app.repository).run catalog
  let operation ← Wire.operation app.source app.operation definition (Arithmetic.safety app.action).isSome catalog
  return (shared, operation)

/-- Inspect a complete standalone JSON transition without running the solver.
Use `Command.lower` for a typed command independent of deployment. -/
def TransitionModel.lower (app : TransitionModel s c e o) : Except String Json := do
  let (state, operation) ← app.lowerParts
  return (toJson state).mergeObj (toJson operation)

end Cohesive.Portable
