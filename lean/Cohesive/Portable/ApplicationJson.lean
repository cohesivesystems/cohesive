import Cohesive.Portable.Link
import Cohesive.Portable.Export
import Cohesive.Portable.Query
import Cohesive.Portable.WorkflowJson

/-!
# Publish a checked application

All operation and endpoint identities have already been resolved. Preserve
declaration order and choose the existing Rust reader's tags, tuples and
per-command verification marker only at this boundary.
-/
namespace Cohesive.Portable
open Lean (Json toJson)

private def endpointJson : IR.Application.Endpoint → Json
  | .jsonLines method op => Json.mkObj [("jsonLines", toJson (method, op.target))]
  | .http route =>
    let (reply, statuses) := match route.operation with
      | .command _ options => (options.reply, options.statuses)
      | _ => (.standard, [])
    let codes := statuses.map fun status => (status.outcome, status.code)
    let fields := #[Json.str route.name, .str route.path, toJson route.operation.target, toJson codes]
    match reply with
    | .standard => Json.mkObj [("http", .arr fields)]
    | .decision => Json.mkObj [("decision", .arr (fields.push .null))]
    | .projected query => Json.mkObj [("decision", .arr (fields.push (toJson query)))]

private def moduleJson (repository : Repository) (group : IR.Application.Module) : Except String Json := do
  let (shared, _) ← (Wire.entityState group.state repository).run {}
  let transitions ← group.transitions.mapM fun command => do
    let doc := command.document
    let fields ← Wire.operation doc.source doc.target.id doc.definition command.requiresArithmetic command.enums
    return Json.mkObj (("revision", toJson doc.target.revision) :: Wire.verification :: fields)
  let queries ← group.state.queries.mapM Wire.readDefinition
  let creates := group.state.creates.map Wire.initializerJson
  return Json.mkObj [("state", Json.mkObj shared), ("transitions", .arr transitions),
    ("queries", toJson queries), ("creates", toJson creates)]

-- This projection emits solver assertions. Keep it private so callers cannot
-- replace a linked definition between verification and publication.
private def encodeApplication (d : IR.Application.Definition) : Except String Json := do
  let modules ← d.entities.mapM (moduleJson d.repository)
  let queries ← d.queries.mapM IR.Query.Document.toJsonModel
  let workflows ← d.workflows.mapM IR.Process.Document.toJsonPair
  return Json.mkObj [("queries", .arr queries), ("application", toJson d.target),
    ("partition", .str d.partition), ("entities", .arr modules),
    ("workflows", .arr workflows), ("endpoints", .arr (d.endpoints.map endpointJson))]

/-- Inspect derived process bodies as JSON, including scheduler-only instructions.
This checks local symbols and control transfers without invoking a solver or host.
External contracts and the availability of recorded bindings require a scheduler. -/
def Application.processModels (app : Application) : Except String Json := do
  let workflows ← app.processDefinitions
  return .arr (← workflows.mapM IR.Process.Document.toJsonPair)

/-- Link once and check every source transition, including private steps.
SMT needs the original typed expressions for witness replay. Only the
linked IR supplies the published contracts. The verification markers cover
individual transitions and make no workflow atomicity claim. -/
private def verifyApplication (app : Application) : IO IR.Application.Definition := do
  let linked ← IO.ofExcept app.lower
  for group in app.entities do
    for .pack op in group.transitions do
      (group.model op app.repository).verifyObligations
  return linked

/-- Publish the original JSON profile with the same verification gate as framed builds. -/
def Application.verifiedModel (app : Application) : IO Json := do
  IO.ofExcept (encodeApplication (← verifyApplication app))

/-- Supply the driver with the complete linked result contracts. A workflow
token alone cannot distinguish changes to its enum revision or semantic case. -/
def Application.verifiedPayload (app : Application) : IO Json := do
  let d ← verifyApplication app
  if d.entities.isEmpty && (d.repository matches .durableAtomicEntity) then
    throw (IO.userError "durable repository requires an entity in the application profile")
  let model ← IO.ofExcept (encodeApplication d)
  let results := d.workflows.map fun w => (w.target, Wire.enumSchema w.definition.result)
  return Json.mkObj [("requires", toJson d.requirements), ("results", toJson results), ("model", model)]

/-- Emit one compact application artifact. A linking or verification failure
produces no partial document. -/
def Application.exportVerified (app : Application) : IO Unit := do
  -- Only the compiler driver selects this projection. The source model
  -- and the obligations above are independent of the output format.
  match ← IO.getEnv "COHESIVE_EXPORT_PROFILE" with
  | none => IO.println (← app.verifiedModel).compress
  | some "application/1" => IO.println (← app.verifiedPayload).compress
  | some profile => throw (IO.userError s!"unsupported export profile '{profile}'")

end Cohesive.Portable
