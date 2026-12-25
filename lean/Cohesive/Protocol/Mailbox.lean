import Cohesive.Protocol.Execution

/-! A durable participant polls a trusted coordinator. A sent request,
transport success or local timeout alone cannot discharge its outbox. -/
namespace Cohesive.Protocol.Conversation
open Portable

/-- Realize selected roles independently. Each resource has a different
owner and each participant can select its own publication adapter. -/
def Deployment.withMailboxes (d : Deployment)
    (stores : List (IR.Ref × Wire.Runtime.SubscriptionStore)) : Except String Deployment := do
  let mut bindings := d.mailboxes?.getD []
  for (role, store) in stores do
    unless d.participants.any (·.role == role) do throw "protocol.unknownRole"
    if bindings.any (·.role == role) then throw "protocol.duplicateRole"
    let b ← resolveJournal store
    if b.resource == d.publication.resource || bindings.any (·.publication.resource == b.resource) then
      throw "protocol.sharedResource"
    bindings := ⟨role, b, none⟩ :: bindings
  if bindings.isEmpty then return d
  return { d with mailboxes? := some (bindings.mergeSort (fun a b => a.role.id <= b.role.id)) }

/-- A local choice carries no clock. The receiving authority timestamps admission. -/
structure Intent where
  /-- Exact wait observed by the participant. -/
  ticket : Ticket
  /-- A message with a stable occurrence identity. Timers are scheduler-only. -/
  input : Input
  deriving BEq, Lean.ToJson

/-- A poll carries the pending intent until the remote decision is known. -/
structure SyncRequest where
  /-- Exact compiled deployment digest. -/
  pin : String
  /-- Address within the protocol. -/
  instanceId : String
  /-- Verified against the host's authorized role. -/
  role : IR.Ref
  /-- Omission requests only the current view. -/
  pending? : Option Intent := none
  deriving BEq, Lean.ToJson

/-- A trusted coordinator returns one consistent cut, never a global outcome. -/
structure SyncReply where
  /-- Correlation includes the exact send and deployment. -/
  request : SyncRequest
  /-- Number of accepted inputs including hidden decisions. -/
  position : Nat
  /-- Only this participant's projection. -/
  view : View Observation
  /-- A lost race or an immutable identity conflict. Transient failures leave work pending. -/
  rejection? : Option Rejection := none
  deriving BEq, Lean.ToJson

/-- The last confirmed projection and unsent or unconfirmed choice share one commit. -/
structure Mailbox where
  /-- Empty before the first committed poll. -/
  latest? : Option SyncReply := none
  /-- At most one unresolved send at the current registration. -/
  pending? : Option Intent := none
  /-- Application-owned local outcomes aligned with visible messages.
  Empty groups cover sent or unsubscribed messages. Never sent to peers. -/
  settlements? : Option (Array (List Wire.Runtime.Payload)) := none
  deriving BEq, Lean.ToJson

/-- Choose a typed message using the current local ticket. Retry the
stored intent verbatim until the coordinator confirms its disposition. -/
def Mailbox.choose (m : Mailbox) (e : Exchange) (id : String)
    (payload : Record e.fields) (inReplyTo : Option (ReplyAddress e) := none)
    (replyTo : Option ReplyRoute := none) : Except String Mailbox := do
  let some reply := m.latest? | throw "protocol.pollFirst"
  let some ticket := reply.view.ticket? | throw "protocol.wrongTarget"
  unless Flow.validRef ⟨id, 1⟩ do throw "protocol.malformed"
  unless e.sender == reply.view.role do throw "protocol.wrongSender"
  unless (Arithmetic.inputs .nil e.fields).eval () payload do throw "protocol.malformed"
  if inReplyTo.any (·.route.protocol != ticket.protocol) || replyTo.any (·.protocol != ticket.protocol) then
    throw "protocol.wrongTarget"
  let value := encode e.fields payload
  let msg : Message := ⟨id, e.sender, e.target, value, replyTo, inReplyTo.map (·.route)⟩
  let intent : Intent := ⟨ticket, .message msg⟩
  if let some pending := m.pending? then
    if pending == intent then return m
    throw "protocol.busy"
  unless msg.follows ticket.position reply.view.messages.back? do throw "protocol.wrongTarget"
  unless reply.view.send.contains e.target do throw "protocol.unexpected"
  if reply.view.forward?.any (· != value) then throw "protocol.changedPayload"
  return { m with pending? := some intent }

/-- One authenticated exchange. Admission is the same operation used
for direct sends. An unstable rejection leaves the participant pending. -/
def Instance.exchange (s : Instance) (request : SyncRequest) (ms : Nat) :
    Except String (Instance × SyncReply) := do
  unless request.instanceId == s.id do throw "protocol.wrongTarget"
  let mut result := s
  let mut rejected := none
  if let some intent := request.pending? then
    let .message m := intent.input | throw "protocol.expectedMessage"
    unless m.sender == request.role do throw "protocol.wrongSender"
    match s.accept ⟨intent.ticket, ms, intent.input⟩ with
    | .ok next => result := next
    | .error reason =>
      unless reason == .conflict || reason == .stale do
        throw ("protocol." ++ (Lean.toJson reason).getStr?.toOption.getD "invalid")
      rejected := some reason
  return (result, ⟨request, result.history.size, ← result.view request.role, rejected⟩)

/-- Apply authenticated evidence to local progress. Scope and payload admission
precede this step. A late poll must never clear newer work. -/
def Mailbox.confirm (m : Mailbox) (reply : SyncReply) : Except String Mailbox := do
  if m.pending?.isNone && m.latest? == some reply then return m
  unless reply.request.pending? == m.pending? do throw "protocol.unmatchedReply"
  if let some prior := m.latest? then
    unless prior.request.pin == reply.request.pin && prior.request.role == reply.request.role &&
        prior.request.instanceId == reply.request.instanceId do throw "protocol.wrongTarget"
    unless prior.position <= reply.position &&
        prior.view.messages.toList.isPrefixOf reply.view.messages.toList &&
        (prior.position != reply.position || prior.view == reply.view) do throw "protocol.regression"
    if m.pending?.isNone && prior.position == reply.position && reply.rejection?.isNone then return m
  let mut previous := none
  for o in reply.view.messages do
    let .message msg := o.input | throw "protocol.expectedMessage"
    unless msg.follows o.ticket.position previous do throw "protocol.invalidProjection"
    previous := some o
  match m.pending?, reply.rejection? with
  | none, none => pure ()
  | some intent, result =>
    let accepted := reply.view.messages.any fun o => o.ticket == intent.ticket && o.input == intent.input
    match result with
    | none => unless accepted do throw "protocol.missingReceipt"
    | some .stale => unless !accepted && reply.position > intent.ticket.position do throw "protocol.invalidReceipt"
    | some .conflict => if accepted then throw "protocol.invalidReceipt"
    | _ => throw "protocol.invalidReceipt"
  | _, _ => throw "protocol.invalidReceipt"
  return { m with latest? := some reply, pending? := none }

end Cohesive.Protocol.Conversation
