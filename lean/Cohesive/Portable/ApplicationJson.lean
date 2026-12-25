import Cohesive.Portable.FrameWire
import Cohesive.Portable.ApplicationWire
import Cohesive.Portable.Link
import Cohesive.Portable.Export
import Cohesive.Portable.Query
import Cohesive.Portable.WorkflowJson

/-!
# Publish a checked application

All operation and endpoint identities have already been resolved. Project
the linked definition into the shared wire layout, retaining declaration
order and attaching the verification marker only after solver checks.
-/
namespace Cohesive.Portable
open Lean (Json toJson)

private def endpoint : IR.Application.Endpoint → Except String Wire.Endpoint
  | .grouped p _ => throw s!"{p.name}: grouped read requires a deployment"
  | .correction c => throw s!"{c.name}: correction requires a deployment"
  | .streamGet name .. | .materialized name .. => throw s!"{name}: materialized reads require a deployment"
  | .jsonLines method op => pure (.jsonLines method op.target)
  | .view name path target policy => pure (.view name path target policy)
  | .transaction name method path target statuses query => pure (.transaction name method path target statuses query)
  | .admission name path target policy => pure (.admission name path target policy)
  | .http route =>
    let (reply, statuses) := match route.operation with
      | .command _ options => (options.reply, options.statuses)
      | _ => (.standard, [])
    let target := route.operation.target
    pure <| match reply with
    | .standard => .http route.name route.path target statuses
    | .decision => .decision route.name route.path target statuses none
    | .action query input errors => .action route.name route.path target statuses query input errors
    | .projected query => .decision route.name route.path target statuses (some query)

private def moduleSpec (repository : Repository) (group : IR.Application.Module) :
    Except String Wire.ModuleSpec := do
  let (state, _) ← (Wire.entityState group.state repository).run {}
  let transitions ← group.transitions.mapM fun command => do
    let doc := command.document
    let fields ← Wire.operation doc.source doc.target.id doc.definition command.requiresArithmetic command.enums
    return (⟨⟨fields, Wire.verification⟩, doc.target.revision, command.subject⟩ : Wire.OperationSpec)
  let queries ← group.state.queries.mapM Wire.readDefinition
  return ⟨state, transitions, queries, group.state.creates.map Wire.initializer,
    if group.concurrency == .optimistic then none else some group.concurrency⟩

-- This projection emits solver assertions. Keep it private so callers cannot
-- replace a linked definition between verification and publication.
private def encodeApplication (d : IR.Application.Definition) :
    Except String (Wire.ApplicationSpec Wire.Relational.QuerySpec (Wire.Program.Process Json)) := do
  return {
    application := d.target, partition := d.partition
    entities := ← d.entities.mapM (moduleSpec d.repository)
    queries? := some (← d.queries.mapM IR.Query.Document.toWire)
    workflows := ← d.workflows.mapM IR.Process.Document.toWire
    service? := d.service?
    endpoints := ← d.endpoints.mapM endpoint }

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
private def verifyApplication (app : Application) (privateRefs : List Handler := []) :
    IO IR.Application.Definition := do
  let linked ← IO.ofExcept (app.lowerChecking privateRefs)
  for group in app.entities do
    for .pack op in group.transitions do
      (group.model op app.repository).verifyObligations
  return linked

/-- Inspect the verified definition and its exact encoding without linking twice. -/
def Application.verifiedDefinition (app : Application) : IO (IR.Application.Definition × Json) := do
  let d ← verifyApplication app
  return (d, toJson (← IO.ofExcept (encodeApplication d)))

/-- Deployment-only bindings are linked and checked alongside other endpoints.
The deployment serializes them separately, so adding a store or route does
not change the digest identifying the underlying execution program. -/
def Application.verifiedDeployment (app : Application) (privateRefs : List Handler := []) :
    IO (IR.Application.Definition × Json) := do
  let d ← verifyApplication app privateRefs
  let endpoints := d.endpoints.filter fun e => !(e matches .materialized ..) && !(e matches .streamGet ..) && !(e matches .correction ..) && !(e matches .grouped ..)
  return (d, toJson (← IO.ofExcept (encodeApplication { d with endpoints })))

/-- Publish the original JSON profile with the same verification gate as framed builds. -/
def Application.verifiedModel (app : Application) : IO Json := do
  return (← app.verifiedDefinition).2

/-- Supply the driver with the complete linked result contracts. A workflow
token alone cannot distinguish changes to its enum revision or semantic case. -/
def Application.verifiedPayload (app : Application) : IO Json := do
  let d ← verifyApplication app
  if d.entities.isEmpty && (d.repository matches .durableAtomicEntity) then
    throw (IO.userError "durable repository requires an entity in the application profile")
  let model ← IO.ofExcept (encodeApplication d)
  let results := d.workflows.map fun w => (w.target, w.definition.result)
  return toJson (Wire.ApplicationPayload.mk d.requirements results model)

/-- Emit one compact application artifact. A linking or verification failure
produces no partial document. -/
def Application.exportVerified (app : Application) : IO Unit := do
  -- Only the compiler driver selects this projection. The source model
  -- and the obligations above are independent of the output format.
  match ← IO.getEnv "COHESIVE_EXPORT_PROFILE" with
  | none => IO.println (← app.verifiedModel).compress
  | some profile =>
    if profile == Wire.Frame.language then IO.println (← app.verifiedPayload).compress
    else throw (IO.userError s!"unsupported export profile '{profile}'")

end Cohesive.Portable
