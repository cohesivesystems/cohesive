import Cohesive.Portable.Flow

/-!
# Named event receivers

A receiver transforms an immutable occurrence into one typed command or
workflow start. Link both ends before evaluating any projection. Delivery,
target commits, receipts and acknowledgement remain separate operations.
-/
namespace Cohesive.Portable
open InteractionGraph

namespace Receiver

/-- Exactly one target with an expression indexed by its declared input.
The key is independent of the command payload and cannot select a partition. -/
inductive Action (fields : Shape) where
  /-- Invoke a transition at a key selected from this event. -/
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
  /-- The event field selecting the local entity ID for a command. -/
  key : Option String
  /-- The existing interaction wire projection. The event is the left binding. -/
  arguments : List (String × Wire.Expr String)
  deriving Lean.ToJson

-- Reuse the checked interaction projection. The event is its sole left
-- binding. No command, ambient state, clock or executable callback is present.
private def Action.mapping : Action fields → IR.Lower Mapping
  | .call _ key args => do
    return ⟨some (← IR.direct key), ← Interaction.projection args⟩
  | .start _ args => do
    return ⟨none, ← Interaction.projection args⟩

end Receiver

/-- Typed source for one named direction and its receiving operation. -/
structure Receiver where
  private mk ::
  /-- Delivery obligations and exact port selectors. -/
  direction : Flow.Declaration
  /-- Original publishing operation for full definition equality at link time. -/
  publisher : Handler
  /-- Named payload, including ordered fields. -/
  event : EventContract
  /-- Pure transformation and target. -/
  action : Receiver.Action event.fields

namespace Receiver

/-- Require membership in the producer's vocabulary at elaboration.
Linking also checks for an actual publication site in its body. -/
def define {root : Entity s} {cmd : Schema} {result : EnumSchema} {events : List EventContract}
    (id : String) (revision : Nat) (source : String)
    (producer : Transition root cmd result (.named events)) (event : EventContract)
    (action : Action event.fields) (policy : Flow.Requirements)
    (_ : event ∈ events := by decide) : Receiver :=
  let target : IR.Ref := ⟨id, revision⟩
  let direction : Flow.Declaration :=
    { target, origin := .transition producer, destination := .receiver target
      via := some (.occurrence (.event event)), requires := policy, source }
  ⟨direction, .mutation (.command producer), event, action⟩

private def site (r : Receiver) : ReceiverSite :=
  ⟨r.direction.target, r.direction.origin, .event r.event, r.action.operation, r.direction.source⟩

/-- One exact flow with the reference interpretation of its payload mapping. -/
structure Route where
  private mk ::
  /-- Checked producer and receiver ports. -/
  flow : Flow
  /-- Trusted application scope for target keys. -/
  partition : String
  /-- Linked source expression for evaluation. -/
  receiver : Receiver
  /-- Inspection projection of the admitted expression in the shared wire vocabulary. -/
  mapping : Mapping

instance : Lean.ToJson Route where
  toJson r := .mkObj [("flow", Lean.toJson r.flow), ("partition", .str r.partition),
    ("operation", Lean.toJson r.receiver.action.operation), ("projection", Lean.toJson r.mapping)]

/-- All public and private computation sites and the corresponding routes. -/
structure Plan where
  private mk ::
  /-- Receiver nodes appear between publications and their invoked operations. -/
  graph : InteractionGraph
  /-- One direction per receiver, in declaration order. -/
  routes : Array Route
  deriving Lean.ToJson

/-- Supply only the logical demands to channel assessment. -/
def Plan.flows (plan : Plan) := plan.routes.map (·.flow)

end Receiver

/-- Resolve all typed references with the application's existing linker.
A private receiver never creates an API endpoint. -/
def Application.linkReceivers (app : Application) (rs : List Receiver) :
    Except String Receiver.Plan := do
  let program ← app.lowerChecking (rs.flatMap fun r => [r.publisher, r.action.handler])
  let graph ← InteractionGraph.derive program (receivers := rs.map Receiver.site)
  let directions ← (graph.linkFlows (rs.map (·.direction))).mapError (Lean.toJson · |>.compress)
  let mut routes := #[]
  for r in rs, flow in directions do
    let (mapping, _) ← (r.action.mapping.run {}).mapError fun err =>
      s!"{r.direction.source}: {r.direction.target.id}: {err}"
    routes := routes.push (⟨flow, app.partition, r, mapping⟩ : Receiver.Route)
  return ⟨graph, routes⟩

namespace Receiver

/-- A named emission supplied by the commit authority. The caller must have
established commitment. A candidate decision alone is insufficient evidence. -/
structure Publication where
  /-- Exact application owning this occurrence. -/
  scope : IR.Ref
  /-- Trusted authority partition, never taken from the projected fields. -/
  partition : String
  /-- Exact transition that committed the publication. -/
  producer : IR.Ref
  /-- Stable logical emission identity across all attempts. -/
  occurrence : String
  /-- Exact contract selected at the emission site. -/
  event : EventContract
  /-- Unmodified source value, retained even when the mapping drops fields. -/
  payload : Record event.fields

/-- Scope a committed named emission without exposing the rest of the decision. -/
def Publication.committed {root : Entity s} {cmd : Schema} {result : EnumSchema}
    {events : List EventContract} (scope : IR.Ref) (partition occurrence : String)
    (producer : Transition root cmd result (.named events)) (fact : Emitted events Record) :
    Publication :=
  ⟨scope, partition, ⟨producer.id, producer.revision⟩, occurrence, fact.contract, fact.payload⟩

/-- Identity of one delivery to one exact consumer, independent of the
physical transport, cursor, lease or attempt. -/
structure DeliveryKey where
  /-- Application revision. -/
  scope : IR.Ref
  /-- Trusted authority partition. -/
  partition : String
  /-- Exact publisher. -/
  producer : IR.Ref
  /-- Exact publication contract. -/
  event : IR.Ref
  /-- Stable emission identity. -/
  occurrence : String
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
  publication : Publication
  /-- Exact consumer identity. -/
  flow : IR.Ref
  /-- Evaluated arguments with their original types. -/
  work : Work

/-- Derive identity from retained source evidence, separately from payload equality. -/
def Invocation.key (i : Invocation) : DeliveryKey :=
  let p := i.publication
  ⟨p.scope, p.partition, p.producer, ⟨p.event.id, p.event.revision⟩, p.occurrence, i.flow⟩

/-- Equal keys alone cannot justify reusing a prior receipt. Compare the
complete contract and original record, including unprojected fields. -/
def Invocation.sameReplay (a b : Invocation) : Bool :=
  a.key == b.key && if h : b.publication.event = a.publication.event then
    IR.sameRecord a.publication.event.fields a.publication.payload (h ▸ b.publication.payload)
  else false

/-- Failure before dispatch, distinct from a target's domain rejection. -/
inductive Problem where
  /-- Publication comes from another application or partition. -/
  | foreignScope
  /-- Selected producer or event has an incompatible revision or layout. -/
  | contract
  /-- No stable delivery identity. -/
  | missingOccurrence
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

/-- Ignore unrelated publications. Fail closed on drift of either selected
identity. A consumer checks its own input independently of all siblings. -/
def Route.prepare (r : Route) (p : Publication) : Except Problem (Option Invocation) := do
  unless p.scope == r.flow.scope && p.partition == r.partition do throw .foreignScope
  let .definition .transition producer := r.flow.declaration.origin | throw .contract
  let event := r.receiver.event
  if p.producer.id != producer.id || p.event.id != event.id then return none
  unless p.producer == producer do throw .contract
  if p.occurrence.trimAscii.isEmpty || p.occurrence.contains '\x00' then throw .missingOccurrence
  if h : p.event = r.receiver.event then
    let work ← r.receiver.action.prepare r.partition (h ▸ p.payload)
    return some ⟨p, r.flow.declaration.target, work⟩
  else throw .contract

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
    let terminal ← op.run i.publication.partition args step read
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

/-- Route one committed publication in declaration order for reference
execution. A sibling's admission failure or adapter error cannot consume another
route's work. This simulation has no persistent inbox or exactly-once guarantee.
Durable hosts must check retained evidence before running each invocation. -/
def Plan.dispatch [Monad m] [MonadExceptOf String m] (plan : Plan) (p : Publication)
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

end Receiver
end Cohesive.Portable
