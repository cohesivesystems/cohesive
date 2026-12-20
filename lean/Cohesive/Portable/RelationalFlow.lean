import Cohesive.Portable.Flow
import Cohesive.Relations.Temporal

/-!
# Relational flow destinations

A named flow transforms an immutable occurrence into one typed command or
workflow start. Link both ends before evaluating any projection. Delivery,
target commits, receipts and acknowledgement remain separate operations.
-/
namespace Cohesive.Portable
open InteractionGraph Temporal

namespace RelationalFlow

/-- Exactly one target with an expression indexed by its declared input.
The key is independent of the command payload and cannot select a partition. -/
inductive Action (fields : Shape) where
  /-- Invoke a transition at a key selected from this result row. -/
  | call {s : Schema} {root : Entity s} {cmd : Schema} {result : EnumSchema} {events : Events}
      (op : Transition root cmd result events) (key : Path fields text)
      (arguments : Expr fields .nil (object cmd.shape))
  /-- Start a workflow with a complete invocation record. -/
  | start {input : Schema} {result : EnumSchema} (op : Workflow input result)
      (arguments : Expr fields .nil (object input.shape))

private def Action.operation : Action fields → Node
  | .call op .. => .transition op
  | .start op .. => .workflow op

private def Action.handler : Action fields → Handler
  | .call op .. => .mutation (.command op)
  | .start op .. => .mutation (.workflow (.pack op))

/-- Resolved command key, when needed, and ordered argument expressions. -/
structure Mapping where
  /-- The result field selecting the local entity ID for a command. -/
  key : Option String
  /-- The existing interaction wire projection. The result row is the left binding. -/
  arguments : List (String × Wire.Expr String)
  deriving Lean.ToJson

-- Reuse the checked interaction projection. The result row is its sole left
-- binding. No command, ambient state, clock or executable callback is present.
private def Action.mapping : Action fields → IR.Lower Mapping
  | .call _ key args => do
    return ⟨some (← IR.direct key), ← Interaction.projection args⟩
  | .start _ args => do
    return ⟨none, ← Interaction.projection args⟩

end RelationalFlow

/-- A named composition of a producer, relational transformation and typed
destination. Source and sink ports are resolved by Application.linkFlows. -/
structure RelationalFlow where
  private mk ::
  /-- The flow owns its revision and delivery identity independently of the ports. -/
  target : IR.Ref
  /-- Diagnostic location of the authored composition. -/
  location : String
  /-- Delivery and settlement obligations at the destination. -/
  requires : Flow.Requirements
  /-- Named relational computation over admitted source occurrences. -/
  relation : StreamRelation
  /-- The destination can only read the result of the relation. -/
  action : RelationalFlow.Action relation.result

namespace RelationalFlow

/-- Declare a destination for a relational computation. The graph derives the
original stream boundary independently of the projected result shape. -/
def define (id : String) (revision : Nat) (source : String) (r : StreamRelation)
    (action : Action r.result) (policy : Flow.Requirements) : RelationalFlow :=
  ⟨⟨id, revision⟩, source, policy, r, action⟩

/-- Derive both endpoint selectors from the typed bindings. There is no
second destination reference that can drift from the invoked operation. -/
def direction (r : RelationalFlow) : Flow.Declaration :=
  let stream := Node.stream r.relation.source
  let producer := (r.relation.source.publisher?.map (.definition .transition ·)).getD stream
  { target := r.target, origin := producer, destination := r.action.operation
    connection := .through stream, requires := r.requires, location := r.location }

/-- Immutable graph sites contributed to a deployment by this flow. -/
def site (r : RelationalFlow) : FlowSite :=
  ⟨r.target, r.relation.source, r.action.operation, r.location⟩

/-- Inspection uses the existing expression encoding for both the scan
predicate and the relational projection. -/
structure Selection where
  /-- Source row predicate, evaluated before any destination expression. -/
  predicate : Wire.Expr String
  /-- Named projected fields. -/
  columns : List (String × Wire.Expr String)
  deriving Lean.ToJson

/-- Lower a source-independent row selection for both application flows
and timer-driven endpoint projections. -/
def Selection.lower (stage : Transform input output) : IR.Lower Selection := do
  let test ← IR.Transition.invariant stage.predicate
  return ⟨Wire.expression Wire.Expr.entity test, ← Interaction.projection stage.project.record⟩

/-- One exact flow with the reference interpretation of its payload mapping. -/
structure Route where
  private mk ::
  /-- Checked producer and sink ports. -/
  flow : Flow
  /-- Trusted application scope for target keys. -/
  partition : String
  /-- Linked source expression for evaluation. -/
  composition : RelationalFlow
  /-- Inspection projection of the admitted expression in the shared wire vocabulary. -/
  mapping : Mapping
  /-- Checked source computation before the destination mapping. -/
  selection : Selection

instance : Lean.ToJson Route where
  toJson r := .mkObj [("flow", Lean.toJson r.flow), ("partition", .str r.partition),
    ("relation", Lean.toJson r.selection),
    ("projection", Lean.toJson r.mapping)]

/-- All public and private computation sites and the corresponding routes. -/
structure Plan where
  private mk ::
  /-- Transformation nodes appear between occurrences and their invoked operations. -/
  graph : InteractionGraph
  /-- One direction per flow, in declaration order. -/
  routes : Array Route
  deriving Lean.ToJson

/-- Supply only the logical demands to channel assessment. -/
def Plan.flows (plan : Plan) := plan.routes.map (·.flow)

end RelationalFlow

/-- Resolve all typed references with the application's existing linker.
A private flow never creates an API endpoint. -/
def Application.linkFlows (app : Application) (rs : List RelationalFlow) :
    Except String RelationalFlow.Plan := do
  for r in rs do
    if let .published .. := r.relation.source then
      if r.relation.publisher.isNone then
        throw s!"{r.location}: event flow requires a typed publisher"
  let program ← app.lowerChecking (rs.flatMap fun r => r.action.handler :: r.relation.publisher.toList)
  let graph ← InteractionGraph.derive program (flows := rs.map RelationalFlow.site)
  let directions ← (graph.linkFlows (rs.map (·.direction))).mapError (Lean.toJson · |>.compress)
  let mut routes := #[]
  for r in rs, flow in directions do
    let (mapping, _) ← (r.action.mapping.run {}).mapError fun err =>
      s!"{r.location}: {r.target.id}: {err}"
    let (selection, _) ← ((RelationalFlow.Selection.lower r.relation.transform).run {}).mapError fun err =>
      s!"{r.location}: {r.target.id}: {err}"
    routes := routes.push (⟨flow, app.partition, r, mapping, selection⟩ : RelationalFlow.Route)
  return ⟨graph, routes⟩

namespace RelationalFlow

/-- A subscriber scopes the original occurrence identity, never a
projection hash, timestamp, array offset or physical cursor. -/
structure DeliveryKey where
  /-- The original publication or change identity. -/
  origin : Temporal.Identity
  /-- Independent receiving direction. -/
  flow : IR.Ref
  deriving BEq, Lean.ToJson

/-- A typed invocation ready for the target's ordinary interpreter. -/
inductive Work where
  /-- Dispatch the projected command with the trusted partition and selected key. -/
  | call {s : Schema} {root : Entity s} {cmd : Schema} {result : EnumSchema} {events : Events}
      (op : Transition root cmd result events) (key : EntityKey root) (arguments : Record cmd.shape)
  /-- Start the exact workflow with its validated request. -/
  | start {input : Schema} {result : EnumSchema} (op : Workflow input result)
      (arguments : Record input.shape)

/-- Preparing work does not acknowledge the delivery or commit a result. -/
structure Invocation where
  private mk ::
  /-- Retain the complete occurrence for replay comparison. -/
  origin : Occurrence
  /-- Exact consumer identity. -/
  flow : IR.Ref
  /-- Evaluated arguments with their original types. -/
  work : Work

/-- Derive identity from retained source evidence, separately from payload equality. -/
def Invocation.key (i : Invocation) : DeliveryKey :=
  ⟨i.origin.identity, i.flow⟩

/-- Equal keys alone cannot justify reusing a prior receipt. Compare the
complete contract and original record, including unprojected fields. -/
def Invocation.sameReplay (a b : Invocation) : Bool :=
  a.flow == b.flow && a.origin.sameReplay b.origin

/-- Failure before dispatch, distinct from a target's domain rejection. -/
inductive Problem where
  /-- Invalid temporal input or foreign source. -/
  | source (error : Temporal.Error)
  /-- Projected key cannot address the entity in this scope. -/
  | invalidKey
  /-- Target validation failed, in declared diagnostic order. -/
  | invalidInput (codes : List String)
  deriving BEq, Lean.ToJson

private def validate (contract : InputContract s) (args : Record s.shape) : Except Problem Unit := do
  let errors := contract.violations args
  unless errors.isEmpty do throw (.invalidInput (errors.map (·.code)))

private def Action.prepare (partition : String) (payload : Record fields) :
    Action fields → Except Problem Work
  | .call op key args => do
    let id := key.read payload
    unless Get.validPartition id do throw .invalidKey
    let command := args.eval payload ()
    validate op.input command
    return .call op ⟨partition, id⟩ command
  | .start (input := input) op args => do
    let request := args.eval payload ()
    validate ({} : InputContract input) request
    return .start op request

private def Route.invokeRow (r : Route) (row : Temporal.Row r.composition.relation.result) :
    Except Problem Invocation := do
  let work ← r.composition.action.prepare r.partition row.value
  return ⟨row.origin, r.flow.declaration.target, work⟩

/-- Ignore unrelated occurrences. Fail closed on drift of either selected
identity. A consumer checks its own input independently of all siblings. -/
def Route.prepare (r : Route) (p : Occurrence) : Except Problem (Option Invocation) := do
  let some row ← (r.composition.relation.observe r.flow.scope r.partition p).mapError Problem.source
    | return none
  return some (← r.invokeRow row)

/-- Validate the complete observation window before preparing destination
work. Repeated evidence is checked before filtering. Nothing is dispatched. -/
def Route.prepareDuring (r : Route) (window : Window) (facts : List Occurrence) :
    Except Problem (Array Invocation) := do
  let rows ← (r.composition.relation.during r.flow.scope r.partition window facts).mapError Problem.source
  rows.mapM r.invokeRow

/-- Reference outcomes do not constitute durable receipts. -/
inductive Outcome where
  /-- The target step reports application or domain rejection. -/
  | command (applied : Bool)
  /-- Preserve both the semantic result case and the authored failure bit. -/
  | workflow (caseId : String) (failed : Bool)
  deriving BEq, Lean.ToJson

/-- Execute using the same effect interpreter as a finite Lean workflow.
The host supplies state and commit semantics. Unsupported scheduler or
transaction requirements propagate as errors without a fallback. -/
def Invocation.run [Monad m] [MonadExceptOf String m] (i : Invocation)
    (step : Workflow.Step → m Bool)
    (read : Workflow.Reader m := fun _ _ _ => throwThe String "missing workflow query reader") :
    m Outcome := do
  match i.work with
  | .call op key args => return .command (← step (.call op key args))
  | .start op args =>
    let terminal ← op.run i.origin.partition args step read
    return .workflow terminal.outcome.id terminal.failed

/-- Per-consumer reference observation. A failed interpreter may have
performed effects already. Only an authoritative receipt can settle them. -/
inductive Observation where
  /-- The projection could not be admitted. No target was invoked. -/
  | invalid (flow : IR.Ref) (reason : Problem)
  /-- The interpreter completed, possibly with a domain rejection. -/
  | finished (key : DeliveryKey) (outcome : Outcome)
  /-- The interpreter failed. This makes no claim about target commitment. -/
  | interrupted (key : DeliveryKey) (reason : String)
  deriving BEq, Lean.ToJson

/-- Route one committed occurrence in declaration order for reference
execution. A sibling's admission failure or adapter error cannot consume another
route's work. This simulation has no persistent inbox or exactly-once guarantee.
Durable hosts must check retained evidence before running each invocation. -/
def Plan.dispatch [Monad m] [MonadExceptOf String m] (plan : Plan) (p : Occurrence)
    (step : DeliveryKey → Workflow.Step → m Bool)
    (read : Workflow.Reader m := fun _ _ _ => throwThe String "missing workflow query reader") :
    m (Array Observation) := do
  let mut observations := #[]
  for route in plan.routes do
    match route.prepare p with
    | .ok none => continue
    | .error reason =>
      observations := observations.push (.invalid route.flow.declaration.target reason)
    | .ok (some i) =>
      let key := i.key
      let observation ← try
        pure (Observation.finished key (← i.run (step key) read))
      catch e => pure (.interrupted key e)
      observations := observations.push observation
  return observations

end RelationalFlow
end Cohesive.Portable
