import Cohesive.Protocol.History
import Cohesive.Portable.RuntimeWire
import Cohesive.Relations.Publication

/-!
# Coordinator-assisted participant projection

One durable authority selects the winning branch. It makes each accepted
message visible to its two roles in the same commit that opens the next
wait. No participant advances on the absence of a message.
-/
namespace Cohesive.Protocol.Conversation
open Portable Portable.InteractionGraph

/-- Exact semantics for a serialized conversation with durable role mailboxes. -/
def profile := "journal-conversation/1"

/-- Only decisions involving this participant. A private branch can change
the next available action, so the authority supplies the active offer. -/
structure LocalStep where
  /-- Global registration site, for inspecting the compiled projection. -/
  phase : String
  /-- Directions this role may initiate. -/
  send : List IR.Ref
  /-- Directions that can arrive at this role. -/
  receive : List IR.Ref
  deriving BEq, Lean.ToJson

/-- Static local behavior. Invisible phases are omitted. -/
structure Participant where
  /-- Exact participant identity in this protocol. -/
  role : IR.Ref
  /-- Available exchanges at each observable phase, in program order. -/
  steps : List LocalStep
  deriving BEq, Lean.ToJson

/-- One linked direction. The two endpoints share this layout. -/
structure Direction where
  /-- Versioned message identity. -/
  target : IR.Ref
  /-- Authorized logical sender. -/
  sender : IR.Ref
  /-- Only this role receives the accepted payload. -/
  receiver : IR.Ref
  /-- Portable scalar record layout. -/
  fields : Wire.Layout
  /-- Delivery demand, checked before choosing the journal. -/
  requires : Flow.Requirements
  /-- Authoring provenance. -/
  location : String
  deriving Lean.ToJson

/-- A local participant owns its projected inbox and a single durable send.
Its database can differ from the decision authority. -/
structure MailboxBinding where
  /-- Exact role whose observations are retained. -/
  role : IR.Ref
  /-- Independent atomic publisher for this role. -/
  publication : PublicationBinding
  /-- When present only this application can commit the local inbox. -/
  owner? : Option IR.Ref := none
  deriving Lean.ToJson

/-- Executable projection of one checked program. -/
structure Deployment where
  /-- Version of the shared authority interpreter. -/
  profile : String
  /-- Revision of the enclosing choreography. -/
  target : IR.Ref
  /-- Initial wait. -/
  initial : String
  /-- Global choices and deadlines. -/
  phases : List (Phase IR.Ref)
  /-- Port bindings and message vocabulary. -/
  directions : List Direction
  /-- Local permissions to be independently checked by the host. -/
  participants : List Participant
  /-- One configured authority for progress and delivery. -/
  publication : PublicationBinding
  /-- Only roles deployed behind a participant exchange need a local store. -/
  mailboxes? : Option (List MailboxBinding) := none
  deriving Lean.ToJson

/-- One committed prefix. The outer publication pins deployment and digest.
Replay derives every outcome and local mailbox anew. -/
structure JournalRecord where
  /-- Execution identity in the protocol's namespace. -/
  instanceId : String
  /-- Time of initial registration. -/
  startedMs : Nat
  /-- Accepted observations, each occupying exactly one position. -/
  history : Array Observation
  deriving Lean.ToJson

/-- Project the role from linked ports. The host issues a ticket for an
enabled send after observing a commit, even across invisible branches. -/
def Program.project (p : Program) (role : IR.Ref) : Except String Participant := do
  unless p.roles.any (·.node == .operator role) do throw "protocol.unknownRole"
  let owned (endpoint : Flow.Declaration → _) (id : IR.Ref) := p.flows.any fun f =>
    f.declaration.target == id && endpoint f.declaration == .operator role
  let steps := p.phases.filterMap fun phase =>
    let ids := phase.choices.map Prod.fst
    let send := ids.filter (owned (·.origin))
    let receive := ids.filter (owned (·.destination))
    if send.isEmpty && receive.isEmpty then none else some (LocalStep.mk phase.name send receive)
  return ⟨role, steps⟩

/-- The journal is the transport. Committed inputs are replayable by
identity. There is no ordered historical seek service or external effect. -/
def journalVariant : Channel.Variant := {
  target := ⟨"protocol/shared-journal", 1⟩
  evidence := ⟨"protocol/serialized-admission", 1⟩
  facilities := [.scopedDelivery, .reliableRetry, .duplicateSuppression, .durablePending,
                 .coupledProgress]
  ordering := .total
}

/-- Resolve a durable protocol authority and check the host resource alias. -/
def resolveJournal (store : Wire.Runtime.SubscriptionStore) : Except String PublicationBinding := do
  let binding ← store.resolve false true
  unless !binding.resource.isEmpty && binding.resource.toList.all
      (fun c => c.isAlphanum || c == '_') do throw "protocol.invalidResource"
  return binding

/-- Alternative to binding separate external channels. Only a shared
atomic authority can run this profile. Retry requires an active client. -/
def Program.deploy (p : Program) (store : Wire.Runtime.SubscriptionStore) :
    Except String Deployment := do
  let binding ← resolveJournal store
  let channel : Channel := ⟨⟨"protocol/journal", 1⟩, [journalVariant], .any⟩
  let report ← (channel.assess p.flows .coupled).mapError (Lean.toJson · |>.compress)
  unless report.selected?.isSome do throw (Lean.toJson report).compress
  let directions ← p.flows.toList.mapM fun f => do
    let .operator sender := f.declaration.origin | throw "protocol.invalidSender"
    let .operator receiver := f.declaration.destination | throw "protocol.invalidReceiver"
    let some (.object fields) := f.sink.payload | throw "protocol.invalidLayout"
    return Direction.mk f.declaration.target sender receiver (← lowerWorkflowInput fields)
      f.declaration.requires f.declaration.location
  let participants ← p.roles.toList.mapM fun r => do
    let .operator role := r.node | throw "protocol.invalidRole"
    p.project role
  return ⟨profile, p.target, p.initial, p.phases, directions, participants, binding, none⟩

/-- Only schedulers and operators can see the global phase and timeout target. -/
structure Status where
  /-- Current phase or terminal business outcome. -/
  state : Next
  /-- Current wait address, absent at completion. -/
  ticket : Option Ticket
  /-- Absolute time for an explicit expiry, or no timer. -/
  deadlineMs : Option Nat
  deriving Lean.ToJson

/-- The application-visible projection. A role gets no global state label,
foreign exchanges or timers for unrelated participants. -/
structure View (entry : Type) where
  /-- Role authorized by the caller. -/
  role : IR.Ref
  /-- Sent and received messages, in acceptance order. -/
  messages : Array entry
  /-- Exactly the active choices this role can send. -/
  send : List IR.Ref
  /-- Messages that can currently arrive. -/
  receive : List IR.Ref
  /-- Supplied only to a participant that can act. -/
  ticket? : Option Ticket := none
  /-- Deadline of the participant's current choice, if finite. -/
  deadlineMs? : Option Nat := none
  /-- An exact forwarding obligation reuses the previous message. -/
  forward? : Option Wire.Runtime.Payload := none
  deriving BEq, Lean.ToJson

/-- Observe a global decision without inventing a timeout for a closed instance. -/
def Instance.status (s : Instance) : Status :=
  ⟨s.state, s.ticket?, s.deadline.toOption.join⟩

/-- Reconstruct local work from accepted evidence only. Invisible decisions
can change a participant's next action, so consult the authority on recovery. -/
def Instance.view (s : Instance) (role : IR.Ref) : Except String (View Observation) := do
  let actor ← s.program.project role
  let messages := s.history.filter fun o => match o.input with
    | .timeout => false
    | .message _ _ id _ => actor.steps.any fun p => p.send.contains id || p.receive.contains id
  let idle : View Observation := { role, messages, send := [], receive := [] }
  let .enter name := s.state | return idle
  let some step := actor.steps.find? (·.phase == name) | return idle
  let active := { idle with send := step.send, receive := step.receive }
  if step.send.isEmpty then return active
  let forward? := do
    let phase ← s.program.phases.find? (·.name == name)
    let _ ← phase.forwardFrom
    let .message _ _ _ payload := (← s.history.back?).input | none
    some payload
  return { active with ticket? := s.ticket?, deadlineMs? := s.status.deadlineMs, forward? }

end Cohesive.Protocol.Conversation
