import Cohesive.Protocol.Mailbox
import Cohesive.Syntax.RelationalFlow

/-! An application can own the local confirmation boundary. A reaction
uses the same typed destination and argument expressions as a flow. -/
namespace Cohesive.Protocol
open Portable

/-- A delivered record gains the instance ID from the trusted ticket.
This profile reserves the name at linking time. -/
abbrev Exchange.delivery (e : Exchange) : Shape := .field "instanceId" text e.fields

/-- An invocation supplies fresh arguments. A resumption targets a specific
existing registration and never allocates a workflow instance. -/
inductive Reaction.Action (fields : Shape) where
  /-- Use the shared command or workflow start semantics. -/
  | invoke (action : RelationalFlow.Action fields)
  /-- Deliver this exchange to an exact workflow instance and wait. -/
  | resume {input : Schema} {result : EnumSchema} (op : Workflow input result)
      (instanceId registration : Path fields text)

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
  /-- Direct text selectors for an existing workflow instance and registration.
  The exchange itself supplies the exact contract and signal record. -/
  resume? : Option (String × String)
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
      | .resume op instanceId registration => do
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
        let ((subject, token), _) ← (do pure (← IR.direct instanceId, ← IR.direct registration) : IR.Lower _).run {}
        if subject == token then throw s!"{r.location}: participant.invalidAddress"
        pure (ReactionPlan.mk e.target ⟨op.id, op.revision⟩ none [] (some (subject, token)) r.location)
    if plans.any (fun p => p.message == e.target && p.operation == plan.operation) then
      throw s!"{r.location}: participant.duplicateReaction"
    plans := plans.push plan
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

macro_rules
  | `(onMessage $e:term as $row:ident resume $op:ident ($inst:ident, $reg:ident)) => do
    let subject ← ExpressionSyntax.scopedPath row inst
    let token ← ExpressionSyntax.scopedPath row reg
    `(Reaction.mk $e (.resume $op (path% $subject) (path% $token)) location%)
  | `(onMessage $e:term as $row:ident call $op:ident ($key:ident) $args:projectionFields) => do
    let path ← ExpressionSyntax.scopedPath row key
    let cmd ← RelationSyntax.boundExpr row none (← `(cohesiveExpr| $args:projectionFields))
    `(Reaction.mk $e (.invoke (.call $op (path% $path) $cmd)) location%)
  | `(onMessage $e:term as $row:ident start $op:ident $args:projectionFields) => do
    let cmd ← RelationSyntax.boundExpr row none (← `(cohesiveExpr| $args:projectionFields))
    `(Reaction.mk $e (.invoke (.start $op $cmd)) location%)

end Cohesive.Protocol
