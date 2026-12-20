import Cohesive.Channel
import Cohesive.Protocol.Ordered
import Cohesive.Protocol.Outbox

/-!
# Composing a channel from a timed feedback protocol

A construction binds two logical directions. Each references one exact
channel configuration. The protocol supplies the state machines at both
ends, including when it is safe to acknowledge. The planner retains every
premise and projects only the guarantees justified at the new boundary.
-/
namespace Cohesive
open Portable

namespace Protocol

/-- Select a concrete configuration for one logical direction. -/
structure Route where
  /-- Versioned channel supplying this direction. -/
  channel : IR.Ref
  /-- Exact configuration of that channel. -/
  variant : IR.Ref
  deriving BEq, Lean.ToJson

/-- Closed rules with typed interpreters. A timeout is always an external
event. The rule decides which outstanding unit, if any, to resend. -/
inductive Rule where
  /-- Sequence positions, buffer gaps and return cumulative ACKs within a live session. -/
  | ordered
  /-- Retain a pending invocation until the remote inbox confirms it.
  The two references attest durable source capture and atomic, serialized
  insert-or-compare at the destination for the entire retry horizon. -/
  | outbox (capture receipt : IR.Ref)
  deriving BEq, Lean.ToJson

/-- The external unit accepted by this construction. -/
def Rule.payload : Rule → Channel.Payload
  | .ordered => .any
  | .outbox .. => .invocation

/-- An ordered carrier is payload-polymorphic. An outbox requires a
checked invocation with complete delivery evidence. Each interpreter
returns both endpoint states and all packets still in flight. -/
def Rule.Interpreter (α : Type) : Rule → Type
  | .ordered => List α → List Action → Ordered.Connection α
  | .outbox .. => RelationalFlow.Invocation → List Action → Outbox.Transfer

/-- Simulate the rule under an adversarial schedule. A stronger underlying
channel can exclude some of the schedules explored here. -/
def Rule.run (α : Type) : (rule : Rule) → rule.Interpreter α
  | .ordered => Ordered.run
  | .outbox .. => fun request => Outbox.run (Outbox.start request)

end Protocol

/-- One versioned construction. This declaration contains no interpreter
functions. Revisions pin both directions, the rule and its assumptions. -/
structure Protocol where
  /-- Identity of this exact composition, used as its channel variant. -/
  target : IR.Ref
  /-- Transport for original and retransmitted data. -/
  data : Protocol.Route
  /-- Transport for responses, including replayed receipts. -/
  feedback : Protocol.Route
  /-- Which endpoint transitions and retry behavior to use. -/
  rule : Protocol.Rule
  /-- Optional evidence that timers fire and clean rounds occur until
  confirmation, with the rule's state available. Otherwise loss may persist. -/
  progress : Option IR.Ref := none
  deriving BEq, Lean.ToJson

namespace Protocol

/-- A rejected construction cannot contribute any facilities. -/
inductive Error where
  /-- A protocol or assumption has an invalid versioned identity. -/
  | invalidReference (target : IR.Ref)
  /-- Alternatives disagree on the input required from the caller. -/
  | mixedPayload (target : IR.Ref)
  /-- A native or composed channel profile is malformed. -/
  | invalidChannel (target : IR.Ref) (problem : Channel.Invalid)
  /-- The catalog has no exact owner, or several owners of this name. -/
  | unresolved (target : IR.Ref)
  /-- The named channel does not contain the exact requested configuration. -/
  | unknownVariant (route : Route)
  /-- The binding cannot exclude fabricated, modified or foreign traffic. -/
  | unscoped (route : Route)
  /-- This route accepts prepared invocations only, excluding protocol packets. -/
  | packetRequired (route : Route)
  /-- Mutually exclusive variants of the same channel cannot be paired. -/
  | incompatible (first second : Route)
  /-- Feedback must pass through lower channels, never the output itself. -/
  | recursive (target : IR.Ref)
  deriving BEq, Lean.ToJson

/-- A pinned configuration and its assumption or lower protocol.
The channel name scopes the variant, including across nested constructions. -/
structure Dependency where
  /-- Exact channel revision. -/
  channel : IR.Ref
  /-- Whole configuration, including its evidence. -/
  variant : Channel.Variant
  /-- Retain the exact lower declaration for composed paths. -/
  construction : Option Protocol
  deriving BEq, Lean.ToJson

private def Dependency.route (d : Dependency) : Route := ⟨d.channel, d.variant.target⟩

/-- Complete dependency evidence for one configuration. Neither direction
can silently borrow facilities from a sibling configuration. -/
structure Binding where
  private mk ::
  /-- The original closed declaration and exact assumptions. -/
  protocol : Protocol
  /-- Transitive configuration pins, including both directions. -/
  dependencies : List Dependency
  deriving Lean.ToJson

/-- Only the receiving boundary is advertised. In particular the remote
receipt and sender dequeue are separate commits. No underlying retention,
ordering or atomicity is inherited by default. -/
def Binding.variant (b : Binding) : Channel.Variant :=
  let p := b.protocol
  let retry := if p.progress.isSome then [Channel.Facility.reliableRetry] else []
  let base : Channel.Variant := {
    target := p.target, evidence := p.target, facilities := .duplicateSuppression :: retry }
  match p.rule with
  | .ordered => { base with ordering := .total, facilities := .scopedDelivery :: base.facilities }
  | .outbox .. => { base with
      facilities := [.occurrenceIdentity, .durablePending, .exactReplay] ++ base.facilities }

/-- A checked channel construction, retained for explanation and simulation. -/
structure Plan where
  private mk ::
  /-- Channel provided to the next layer. -/
  target : IR.Ref
  /-- A single service boundary shared by all alternatives. -/
  payload : Channel.Payload
  /-- Alternatives in canonical variant order. -/
  bindings : List Binding
  deriving Lean.ToJson

/-- Project the guarantees for the application matcher. Use the complete
plan when stacking protocols so dependency pins survive. -/
def Plan.channel (plan : Plan) : Channel :=
  ⟨plan.target, plan.bindings.map Binding.variant, plan.payload⟩

/-- A native offer is a trust boundary. A composed supply carries its
lower-level pins so two paths cannot silently choose different variants. -/
inductive Supply where
  /-- Native evidence supplied by an adapter. -/
  | native (channel : Channel)
  /-- A previously checked protocol. -/
  | composed (plan : Plan)

private def Supply.target : Supply → IR.Ref
  | .native c => c.target
  | .composed p => p.target

private def resolve (catalog : List Supply) (r : Route) : Except Error (List Dependency) := do
  let [s] := catalog.filter (·.target.id == r.channel.id) | throw (.unresolved r.channel)
  unless s.target == r.channel do throw (.unresolved r.channel)
  let (v, recipe, prior) ← match s with
    | .native c => do
      if c.payload != .any then throw (.packetRequired r)
      let variants ← c.checkedVariants.mapError (.invalidChannel c.target)
      let some v := variants.find? (·.target == r.variant) | throw (.unknownVariant r)
      pure (v, none, [])
    | .composed p => do
      if p.payload != .any then throw (.packetRequired r)
      let some b := p.bindings.find? (·.protocol.target == r.variant) | throw (.unknownVariant r)
      pure (b.variant, some b.protocol, b.dependencies)
  unless v.facilities.contains .scopedDelivery do throw (.unscoped r)
  return ⟨r.channel, v, recipe⟩ :: prior

private def dependencies (catalog : List Supply) (output : IR.Ref) (p : Protocol) :
    Except Error (List Dependency) := do
  let mut pins := #[]
  for route in [p.data, p.feedback] do
    if route.channel.id == output.id then throw (.recursive output)
    for d in ← resolve catalog route do
      if d.channel.id == output.id then throw (.recursive output)
      if let some previous := pins.find? (fun prior : Dependency => prior.channel.id == d.channel.id) then
        if previous != d then throw (.incompatible previous.route d.route)
      else
        pins := pins.push d
  return pins.toList

/-- Resolve both directions before deriving any guarantees. This operation
is independent of the application. No runtime adapter is selected here. -/
def compile (target : IR.Ref) (catalog : List Supply) (alternatives : List Protocol) :
    Except Error Plan := do
  let some first := alternatives.head? | throw (.invalidChannel target .invalidChannel)
  let payload := first.rule.payload
  let mut bindings := #[]
  for p in alternatives.mergeSort (fun a b => a.target.id <= b.target.id) do
    if p.rule.payload != payload then throw (.mixedPayload target)
    let refs := match p.rule with
      | .ordered => []
      | .outbox source destination => [source, destination]
    for ref in refs ++ p.progress.toList do
      unless Flow.validRef ref do throw (.invalidReference ref)
    let pins ← dependencies catalog target p
    bindings := bindings.push (⟨p, pins⟩ : Binding)
  let plan : Plan := ⟨target, payload, bindings.toList⟩
  let _ ← plan.channel.checkedVariants.mapError (.invalidChannel target)
  return plan

end Protocol
end Cohesive
