import Cohesive.Protocol.Mailbox
import Cohesive.Syntax.RelationalFlow

/-! An application can own the local confirmation boundary. A reaction
uses the same typed destination and argument expressions as a flow. -/
namespace Cohesive.Protocol
open Portable

/-- A delivered record gains the instance ID from the trusted ticket.
This profile reserves the name at linking time. -/
abbrev Exchange.delivery (e : Exchange) : Shape := .field "instanceId" text e.fields

/-- Addressing belongs to the receiver. Business correlation uses an
equality between immutable workflow input and an authenticated delivery. -/
inductive WaitAddress (input fields : Shape) where
  /-- Compatibility with senders that explicitly carry both identifiers. -/
  | exact (instanceId registration : Path fields text)
  /-- Consume the opaque return address on the reply envelope. -/
  | reply
  /-- Resolve exactly one current registration by a domain key. -/
  | correlate (key : Path input text) (value : Path fields text)

/-- Portable selectors checked against the linked workflow and exchange. -/
inductive WaitRoute where
  /-- Two direct fields on the delivery. -/
  | exact (instanceId registration : String)
  /-- An occurrence-specific return address. -/
  | reply
  /-- A direct text field on each side of the equality. -/
  | correlate (key value : String)
  deriving Lean.ToJson

private def WaitAddress.lower : WaitAddress input fields → IR.Lower WaitRoute
  | .exact instanceId registration => do
    let subject ← IR.direct instanceId
    let token ← IR.direct registration
    if subject == token then throw "participant.invalidAddress"
    return .exact subject token
  | .reply => pure .reply
  | .correlate key value => do return .correlate (← IR.direct key) (← IR.direct value)

/-- An invocation supplies fresh arguments. A resumption targets a specific
existing registration and never allocates a workflow instance. -/
inductive Reaction.Action (fields : Shape) where
  /-- Use the shared command or workflow start semantics. -/
  | invoke (action : RelationalFlow.Action fields)
  /-- Deliver this exchange to an exact workflow instance and wait. -/
  | resume {input : Schema} {result : EnumSchema} (op : Workflow input result)
      (address : WaitAddress input.shape fields)

private def Reaction.Action.handler : Action fields → Handler
  | .invoke action => action.handler
  | .resume op .. => .mutation (.workflow (.pack op))

/-- A private destination for one incoming direction. -/
structure Reaction where
  /-- Source contract, checked against the exact compiled direction. -/
  source : Exchange
  /-- Typed application invocation. -/
  action : Reaction.Action source.delivery
  /-- Diagnostic source location of the receiver. -/
  location : String

/-- One application owns local confirmation for this participant. -/
structure ParticipantBinding where
  /-- The same checked protocol that the coordinator runs. -/
  protocol : Conversation.Deployment
  /-- Local actor. -/
  role : IR.Ref
  /-- Explicit subscriptions, in execution order per observation. -/
  reactions : List Reaction

/-- Bind an inbox to its application. Standalone confirmation would bypass
the application transaction and is disabled for this role. -/
def Conversation.Deployment.withApplication (d : Conversation.Deployment) (role : IR.Ref)
    (app : Application) (store : Wire.Runtime.SubscriptionStore) : Except String Conversation.Deployment := do
  let publication ← resolveJournal store
  unless Lean.toJson publication == Lean.toJson (← resolveJournal (.postgres publication.resource)) do
    throw "participant.wrongAuthority"
  let next ← d.withMailboxes [(role, store)]
  let bindings := (next.mailboxes?.getD []).map fun b =>
    if b.role == role then { b with owner? := some ⟨app.id, app.revision⟩ } else b
  return { next with mailboxes? := some bindings }

/-- A linked receiver reuses the flow destination representation. -/
structure ReactionPlan where
  /-- Exact incoming direction. -/
  message : IR.Ref
  /-- Exact operation in the linked application. -/
  operation : IR.Ref
  /-- The command subject selector. Absent on workflow admission. -/
  key? : Option String
  /-- Checked projections from the delivery record. -/
  arguments : List (String × Wire.Expr String)
  /-- Resolve an existing wait before delivering the exact exchange. -/
  resume? : Option WaitRoute
  /-- Receiver declaration site. -/
  location : String
  deriving Lean.ToJson

/-- Keep the exact protocol bytes inside the application deployment, just
as the deployment retains the application model. -/
structure ParticipantPlan (M : Type) where
  /-- Canonical protocol deployment consumed independently by each role. -/
  protocol : M
  /-- Local participant reference. -/
  role : IR.Ref
  /-- One or more private invocations in declaration order. -/
  reactions : List ReactionPlan
  deriving Lean.ToJson

private def checkPort (p : Conversation.Deployment) (port : IR.Process.ExchangePort)
    (sender : IR.Ref) : Except String Unit := do
  let some d := p.directions.find? (·.target == port.target) | throw "participant.unknownMessage"
  unless d.sender == sender && port.sender == d.sender && port.receiver == d.receiver &&
      port.fields == d.fields do throw "participant.wrongDirection"

private def checkNext (p : Conversation.Deployment) (incoming outgoing : IR.Ref) : Except String Unit := do
  for phase in p.phases do
    for (message, outcome) in phase.choices do
      if message != incoming then continue
      let .enter next := outcome | throw "participant.noReplyTurn"
      unless p.phases.any (fun q => q.name == next && q.choices.any (·.1 == outgoing)) do
        throw "participant.noReplyTurn"

/-- Every destination must resolve inside the application. The participant
and application must use the very same synchronous PostgreSQL authority. -/
def ParticipantBinding.lower (b : ParticipantBinding) (app : Application) (resource : String)
    (durable : Bool) : Except String (ParticipantPlan Lean.Json) := do
  let some localBinding := (b.protocol.mailboxes?.getD []).find? (·.role == b.role)
    | throw "participant.unboundRole"
  unless localBinding.owner? == some ⟨app.id, app.revision⟩ do throw "participant.wrongOwner"
  let expected ← Conversation.resolveJournal (.postgres resource)
  unless Lean.toJson localBinding.publication == Lean.toJson expected do throw "participant.wrongAuthority"
  unless app.repository matches .durableReceipts do throw "participant.requiresReceipts"
  if b.reactions.isEmpty then throw "participant.empty"
  let linked ← app.lowerChecking (b.reactions.map (·.action.handler))
  let graph ← InteractionGraph.derive linked
  let mut plans : Array ReactionPlan := #[]
  for r in b.reactions do
    let e := r.source
    let some d := b.protocol.directions.find? (·.target == e.target)
      | throw s!"{r.location}: participant.unknownMessage"
    unless d.receiver == b.role && e.receiver == b.role && e.sender == d.sender &&
        !(e.fields.names.contains "instanceId") &&
        Lean.toJson d.fields == Lean.toJson (← lowerWorkflowInput e.fields) do
      throw s!"{r.location}: participant.wrongMessage"
    let plan ← match r.action with
      | .invoke action => do
        let .definition _ op := action.operation | throw "participant.invalidOperation"
        let (mapping, _) ← action.mapping.run {}
        if mapping.key.isNone && !durable then throw s!"{r.location}: participant.requiresJournal"
        pure (ReactionPlan.mk e.target op mapping.key mapping.arguments none r.location)
      | .resume op address => do
        unless durable && op.durability == .required do throw s!"{r.location}: participant.requiresJournal"
        let incoming := graph.incoming (.workflow op)
        let signals := incoming.filter (·.origin == .signal e.target)
        let notice := incoming.any fun edge =>
          edge.origin == .incoming e.target && (edge.use matches .awaits none _)
        let typed := !signals.isEmpty && signals.all fun edge =>
          match edge.use with
          | .receivesMessage _ fields none _ => Lean.toJson fields == Lean.toJson d.fields
          | _ => false
        unless (notice && signals.isEmpty) || (!notice && typed) do
          throw s!"{r.location}: participant.incompatibleWait"
        let (route, _) ← address.lower.run {} |>.mapError fun reason => s!"{r.location}: {reason}"
        pure (ReactionPlan.mk e.target ⟨op.id, op.revision⟩ none [] (some route) r.location)
    if plans.any (fun p => p.message == e.target && p.operation == plan.operation) then
      throw s!"{r.location}: participant.duplicateReaction"
    if let some route := plan.resume? then
      if plans.any (fun p => p.message == e.target && p.resume?.any (fun other =>
          (route matches .reply) || (other matches .reply))) then
        throw s!"{r.location}: participant.ambiguousReply"
    plans := plans.push plan
  -- Check each path against its actual predecessor. A repeated contract
  -- may be used at multiple sites but each site owns a distinct continuation.
  for edge in graph.edges do
    let .stages port := edge.use | continue
    let .definition .workflow op := edge.origin | throw "participant.invalidSender"
    if linked.endpoints.any (·.target == op) then throw "participant.exclusiveStart"
    checkPort b.protocol port b.role
    let starts := plans.filter (fun p => p.operation == op && p.resume?.isNone && p.key?.isNone)
    if starts.isEmpty then throw "participant.missingStart"
    let turns := (graph.incoming edge.origin).filterMap fun e => match e.use with
      | .awaitsTurn _ response next => some (next.target, response.target)
      | _ => none
    if let .continuation label :: _ := edge.path then
      if !turns.isEmpty then
        let some (_, incoming) := turns.find? (·.1 == label) | throw "participant.indirectTurn"
        checkNext b.protocol incoming port.target
        continue
    for start in starts do checkNext b.protocol start.message port.target
  for edge in graph.edges do
    let .awaitsTurn sent response _ := edge.use | continue
    checkPort b.protocol response response.sender
    unless response.receiver == b.role do throw "participant.invalidReplyPort"
    if plans.any (fun p => p.message == response.target &&
        edge.destination == .definition .workflow p.operation) then throw "participant.ambiguousReply"
    checkNext b.protocol sent response.target
  return ⟨Lean.toJson b.protocol, b.role, plans.toList⟩

open Lean
open scoped Cohesive.ExpressionSyntax

/-- Project an incoming message into a keyed entity command. -/
scoped syntax:lead "onMessage " term:max &"as" ident &"call" ident "(" ident ")" projectionFields : term
/-- Project an incoming message into a durable workflow start. -/
scoped syntax:lead "onMessage " term:max &"as" ident &"start" ident projectionFields : term

/-- Address an existing workflow wait by instance and opaque registration.
The message never chooses a continuation or supplies the admission clock. -/
scoped syntax:lead "onMessage " term:max &"as" ident &"resume" ident "(" ident "," ident ")" : term

/-- Require the typed reply address issued for the wait. -/
scoped syntax:lead "onMessage " term:max &"resume" ident &"via" &"reply" : term
/-- Match an immutable workflow input to a message by a domain key. -/
scoped syntax:lead "onMessage " term:max &"as" ident &"resume" ident
  &"matching" ident " => " ident " == " ident : term

macro_rules
  | `(onMessage $e:term resume $op:ident via reply) =>
    `(Reaction.mk $e (.resume $op .reply) location%)
  | `(onMessage $e:term as $row:ident resume $op:ident matching $input:ident => $k:ident == $v:ident) => do
    if input.getId == row.getId then Macro.throwErrorAt input "expected distinct input and message binders"
    let key ← ExpressionSyntax.scopedPath input k
    let value ← ExpressionSyntax.scopedPath row v
    `(Reaction.mk $e (.resume $op (.correlate (path% $key) (path% $value))) location%)
  | `(onMessage $e:term as $row:ident resume $op:ident ($inst:ident, $reg:ident)) => do
    let subject ← ExpressionSyntax.scopedPath row inst
    let token ← ExpressionSyntax.scopedPath row reg
    `(Reaction.mk $e (.resume $op (.exact (path% $subject) (path% $token))) location%)
  | `(onMessage $e:term as $row:ident call $op:ident ($key:ident) $args:projectionFields) => do
    let path ← ExpressionSyntax.scopedPath row key
    let cmd ← RelationSyntax.boundExpr row none (← `(cohesiveExpr| $args:projectionFields))
    `(Reaction.mk $e (.invoke (.call $op (path% $path) $cmd)) location%)
  | `(onMessage $e:term as $row:ident start $op:ident $args:projectionFields) => do
    let cmd ← RelationSyntax.boundExpr row none (← `(cohesiveExpr| $args:projectionFields))
    `(Reaction.mk $e (.invoke (.start $op $cmd)) location%)

end Cohesive.Protocol
