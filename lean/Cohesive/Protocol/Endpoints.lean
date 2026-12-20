import Cohesive.Protocol.Feedback
import Cohesive.Portable.RelationalFlow
import Cohesive.Processes.Process

/-!
# Two stateful endpoints

The timer evaluates a zero-or-one relation on the sender. Each arrival runs
one ordinary entity transition. The reply projects the resulting receiver
snapshot, including the unchanged snapshot after guard rejection. Only the
scheduler can deliver it to the other endpoint.
-/
namespace Cohesive.Protocol
open Portable Portable.InteractionGraph

/-- The sender owns the timer and confirmation state. The receiver owns
the response projection. Both data directions are indexed by their complete
ordered field layouts. Neither transition can emit unrelated effects. -/
structure Endpoints where
  /-- Schema of the sender's control state. -/
  {senderSchema : Schema}
  /-- Schema of the receiver's control state. -/
  {receiverSchema : Schema}
  /-- Exact sender identity. -/
  sender : Entity senderSchema
  /-- Exact receiver identity. -/
  receiver : Entity receiverSchema
  /-- Forward packet fields. -/
  {data : Shape}
  /-- Reverse packet fields. -/
  {ack : Shape}
  /-- The receiver's decision vocabulary. -/
  {receiveResult : EnumSchema}
  /-- The sender's decision vocabulary. -/
  {confirmResult : EnumSchema}
  /-- A suppressed row leaves the wire unchanged. -/
  retry : Transform senderSchema.shape data
  /-- Apply the received packet to the receiver's state. -/
  receive : Portable.Transition receiver data receiveResult
  /-- A total projection guarantees one reply per delivered packet. -/
  reply : Mapping receiverSchema.shape ack
  /-- Apply the received reply to the sender's state. -/
  confirm : Portable.Transition sender ack confirmResult

namespace Endpoints

/-- Initial endpoint observations supplied by the surrounding simulation. -/
abbrev State (p : Endpoints) := Record p.senderSchema.shape × Record p.receiverSchema.shape

/-- The feedback scheduler retains both control snapshots and in-flight packets. -/
abbrev Trace (p : Endpoints) :=
  Session (Record p.senderSchema.shape) (Record p.receiverSchema.shape) (Record p.data) (Record p.ack)

-- Invoke then project from the post-decision row. Process.invoke already
-- supplies the original row on rejection. No second guard evaluator.
/-- Run one local reaction. Both outcomes return the current snapshot. -/
def react (t : Cohesive.Transition s c (.named []) k) (state : Record s)
    (input : Record c) : Record s :=
  let process : Process s c .nil (.named []) (.object s) :=
    .invoke t (.ret .snapshot) (.ret .snapshot)
  (process.run input [] state).outcome

/-- Interpret the control declarations using the same relational evaluator
and one-step processes as application code. -/
def feedback (p : Endpoints) : Feedback (Record p.senderSchema.shape) (Record p.receiverSchema.shape)
    (Record p.data) (Record p.ack) where
  retry := p.retry.apply
  receive state packet :=
    let next := react p.receive.action state packet
    (next, p.reply.apply next)
  confirm state ack := react p.confirm.action state ack

/-- Enter with an empty wire. The first timeout asks the sender for work. -/
def run (p : Endpoints) (initial : p.State) (schedule : List Action) : p.Trace :=
  p.feedback.run ⟨initial.1, initial.2, []⟩ schedule

private def peer (e : Entity s) : Node := .definition .entity ⟨e.id, e.revision⟩

/-- Project the two typed handoffs. The nominal argument boundary identifies
the exact receiving operation even for structurally identical messages. -/
def ports (p : Endpoints) : Array Computation :=
  let receive := Node.transition p.receive
  let confirm := Node.transition p.confirm
  let direction (root localOp remoteOp : Node) (input output : Shape) : Computation :=
    { node := root
      inputs := #[{ boundary := .argument localOp, payload := some (.object input) }]
      outputs := #[{ boundary := .argument remoteOp, payload := some (.object output) }] }
  #[direction (peer p.sender) confirm receive p.ack p.data,
    direction (peer p.receiver) receive confirm p.data p.ack]

-- Each transition names its incoming direction. Scoped packets alone
-- imply neither suppression of duplicates nor eventual delivery.
private def directions (p : Endpoints) : List Flow.Declaration :=
  let edge (src dst : Node) (target : IR.Ref) (location : String) : Flow.Declaration :=
    { target, origin := src, destination := dst, location, requires := { delivery := .bestEffort } }
  [edge (peer p.sender) (peer p.receiver) ⟨p.receive.id, p.receive.revision⟩ p.receive.source,
   edge (peer p.receiver) (peer p.sender) ⟨p.confirm.id, p.confirm.revision⟩ p.confirm.source]

/-- Inspectable command, including the entity layout, revision and declaration site. -/
structure Step where
  /-- Addressed state and identity selectors. -/
  owner : Wire.Entity
  /-- Exact command revision. -/
  revision : Nat
  /-- Existing transition codec, including normalized expressions. -/
  command : Wire.CommandFields
  deriving Lean.ToJson

/-- Closed projection of a protocol's two stateful peers. -/
structure Document where
  /-- Sender and receiver with exact operation boundaries. -/
  peers : Array Computation
  /-- Linked data and response flows, in that order. -/
  directions : Array Flow
  /-- The timer-driven conditional projection. -/
  retry : RelationalFlow.Selection
  /-- Forward operation. -/
  receive : Step
  /-- Response over the receiver snapshot. -/
  reply : List (String × Wire.Expr String)
  /-- Reverse operation. -/
  confirm : Step
  deriving Lean.ToJson

private def lowerStep {root : Entity s} {input : Shape} {decision : EnumSchema}
    (op : Portable.Transition root input decision) : IR.Lower Step := do
  unless Flow.validRef ⟨root.id, root.revision⟩ && Flow.validRef ⟨op.id, op.revision⟩ &&
      !op.source.isEmpty do throw s!"invalid endpoint or transition identity: {op.id}"
  unless s.fields.isEmpty && op.input.defaults.isEmpty && op.input.rules.isEmpty &&
      op.createIfAbsent.isNone do
    throw s!"{op.id}: expected existing control state and unrefined, normalized messages"
  let doc ← op.lowerIn
  let owner ← Wire.entitySpec doc.definition.owner
  let command ← ofExcept <| Wire.operation doc.source op.id doc.definition
    (Arithmetic.safety op.action).isSome (← get)
  return ⟨owner, op.revision, command⟩

/-- Check every branch with the ordinary command lowerer. The same enum
catalog covers both directions and their relational expressions. -/
def lower (p : Endpoints) (scope : IR.Ref) : Except String Document := do
  if p.sender.id == p.receiver.id then throw "expected distinct endpoint owners"
  if p.receive.id == p.confirm.id then throw "expected distinct endpoint transitions"
  let peers := p.ports
  let linked ← (Flow.link scope peers p.directions).mapError (Lean.toJson · |>.compress)
  let build : IR.Lower Document := do
    let receive ← lowerStep p.receive
    let confirm ← lowerStep p.confirm
    let retry ← RelationalFlow.Selection.lower p.retry
    let reply ← Interaction.projection p.reply.record
    return ⟨peers, linked, retry, receive, reply, confirm⟩
  return (← build.run {}).1

end Endpoints
end Cohesive.Protocol
