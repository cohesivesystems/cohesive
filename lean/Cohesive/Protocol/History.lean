import Cohesive.Protocol.Conversation

/-! Reference admission and replay for one serial conversation. A transport
adapter supplies authenticated roles, stable occurrence IDs and time.
Accepted history is the authority. No caller can choose the next phase. -/
namespace Cohesive.Protocol.Conversation
open Portable

/-- Address a specific visit to a phase, including repeated visits in a loop. -/
structure Ticket where
  /-- Exact choreography revision. -/
  protocol : IR.Ref
  /-- Unique execution or attempt in this scope. -/
  instanceId : String
  /-- Zero-based position of this wait. -/
  position : Nat
  deriving BEq, Lean.ToJson, Lean.FromJson

/-- Serialized return address issued from a live workflow wait. The opaque
registration identifies one occurrence. It grants no authority to send. -/
structure ReplyRoute where
  /-- Exact conversation revision. -/
  protocol : IR.Ref
  /-- Exact exchange revision. -/
  message : IR.Ref
  /-- Identity assigned by the durable workflow journal. -/
  registration : String
  deriving BEq, Lean.ToJson, Lean.FromJson

/-- A reply address binds the sender to the exchange's payload schema. -/
structure ReplyAddress (e : Exchange) where
  private mk ::
  /-- Transport metadata kept separate from business fields. -/
  route : ReplyRoute

/-- Check the nominal exchange before constructing a typed return address. -/
def ReplyRoute.bind (r : ReplyRoute) (e : Exchange) : Except String (ReplyAddress e) := do
  unless r.message == e.target && Flow.validRef r.protocol && Flow.validRef ⟨r.registration, 1⟩ do
    throw "protocol.invalidReplyAddress"
  return ⟨r⟩

/-- An occurrence and its optional direct request identity. Ordinary
messages retain their original encoding and replay identity. -/
structure Message where
  /-- Stable emission within this conversation instance. -/
  id : String
  /-- Authenticated role. -/
  sender : IR.Ref
  /-- Nominal message contract. -/
  flow : IR.Ref
  /-- Normalized business record. -/
  payload : Lean.Json
  /-- A request offers this return address to its direct recipient. -/
  replyTo? : Option ReplyRoute := none
  /-- Present only for a reply to a specific wait. -/
  inReplyTo? : Option ReplyRoute := none
  deriving BEq, Lean.ToJson, Lean.FromJson

/-- The scheduler can deliver a typed message or report a timer firing.
The adapter owns authentication. A role name is not a credential. -/
inductive Input where
  /-- Stable identity scoped to the instance, exact sender and direction, normalized fields. -/
  | message : Message → Input
  /-- Explicit expiry evidence for the addressed registration. -/
  | timeout
  deriving BEq, Lean.ToJson, Lean.FromJson

/-- One external observation. Time is the scheduler's observation time,
independent of any domain timestamp in a message. -/
structure Observation where
  /-- Address captured when the wait opened. -/
  ticket : Ticket
  /-- Nonnegative signed 64-bit milliseconds in one clock domain. -/
  timeMs : Nat
  /-- No arrival can supply its own successor. -/
  input : Input
  deriving BEq, Lean.ToJson, Lean.FromJson

/-- A role projection can omit other participants' messages. Only adjacent
positions constitute a direct response to an advertised address. -/
def Message.follows (m : Message) (position : Nat) (previous : Option Observation) : Bool :=
  match previous with
  | some ⟨t, _, .message prior⟩ =>
    t.position + 1 != position || !prior.replyTo?.any (·.message == m.flow) || prior.replyTo? == m.inReplyTo?
  | _ => true

/-- Typed constructor for simulations and adapters. Admission still checks
the lowered direction, origin and record against the pinned program. -/
def observe (e : Exchange) (ticket : Ticket) (timeMs : Nat) (id : String)
    (payload : Record e.fields) (replyTo : Option ReplyRoute := none) : Observation :=
  ⟨ticket, timeMs, .message ⟨id, e.sender, e.target, encode e.fields payload, replyTo, none⟩⟩

/-- Bind the address received with a request to its expected reply schema. -/
def Message.replyAddress (m : Message) (e : Exchange) : Except String (ReplyAddress e) := do
  let some r := m.replyTo? | throw "protocol.missingReplyAddress"
  r.bind e

/-- Emit a fresh occurrence on an existing ticket with the address the
requester supplied. Reuse the same ID and address when retrying. -/
def ReplyAddress.reply {e : Exchange} (a : ReplyAddress e) (ticket : Ticket)
    (timeMs : Nat) (id : String) (payload : Record e.fields) : Except String Observation := do
  unless ticket.protocol == a.route.protocol do throw "protocol.wrongTarget"
  return ⟨ticket, timeMs, .message ⟨id, e.sender, e.target, encode e.fields payload, none, some a.route⟩⟩

/-- Rejected observations never publish a new state. -/
inductive Rejection where
  /-- Different protocol, execution or future registration. -/
  | wrongTarget
  /-- A different observation already won this registration. -/
  | stale
  /-- Reused occurrence identity with different evidence. -/
  | conflict
  /-- The protocol has already reached a terminal outcome. -/
  | closed
  /-- Invalid, regressing or overflowing clock. -/
  | clock
  /-- No such direction is enabled in the current phase. -/
  | unexpected
  /-- The direction belongs to a different role. -/
  | wrongSender
  /-- A message needs a stable identity and the complete declared layout. -/
  | malformed
  /-- A forwarded record must be identical to the one received. -/
  | changedPayload
  /-- No deadline, or the timer fired too early. -/
  | premature
  /-- A new message arrived past the deadline. The timer remains a separate input. -/
  | late
  /-- The journal is incompatible with this program or has a noncanonical history. -/
  | history
  deriving BEq, Lean.ToJson

/-- Reference state carries its program so a caller cannot resume with a
different specification. Only accepted events are journaled. -/
structure Instance where
  private mk ::
  /-- Admitted choreography. -/
  program : Program
  /-- Execution identity. -/
  id : String
  /-- Initial time supplied by the owner. -/
  startedMs : Nat
  /-- Active phase or terminal domain outcome. -/
  state : Next
  /-- Accepted evidence in registration order. -/
  history : Array Observation

/-- The current wait, absent after a terminal decision. -/
def Instance.ticket? (s : Instance) : Option Ticket :=
  match s.state with
  | .enter _ => some ⟨s.program.target, s.id, s.history.size⟩
  | .finish _ => none

private def current (s : Instance) : Except Rejection (Phase IR.Ref) := do
  let .enter name := s.state | throw .closed
  let some phase := s.program.phases.find? (·.name == name) | throw .history
  return phase

private def entered (s : Instance) := (s.history.back?.map (·.timeMs)).getD s.startedMs

/-- A timeout is relative to this visit. An unbounded wait has no deadline. -/
def Instance.deadline (s : Instance) : Except Rejection (Option Nat) := do
  let some (duration, _) := (← current s).timeout | return none
  let due := entered s + duration
  if due ≥ 2^63 then throw .clock
  return some due

/-- Open the initial registration with explicit time. -/
def Program.start (p : Program) (id : String) (ms : Nat) : Except Rejection Instance := do
  unless Flow.validRef ⟨id, 1⟩ do throw .wrongTarget
  if ms ≥ 2^63 then throw .clock
  let s : Instance := ⟨p, id, ms, .enter p.initial, #[]⟩
  let _ ← s.deadline
  return s

private def checkMessage (p : Program) (sender flow : IR.Ref) (payload : Lean.Json) :
    Except Rejection Unit := do
  let some f := p.flows.find? (·.declaration.target == flow) | throw .unexpected
  unless f.declaration.origin == .operator sender do throw .wrongSender
  let some (.object layout) := f.sink.payload | throw .malformed
  let row ← (decode layout payload).mapError fun _ => Rejection.malformed
  unless encode layout row == payload && (Arithmetic.inputs .nil layout).eval () row do throw .malformed

private def checkIdentity (s : Instance) (o : Observation) : Except Rejection Unit := do
  unless o.ticket.protocol == s.program.target && o.ticket.instanceId == s.id do throw .wrongTarget
  if let .message m := o.input then
    let id := m.id
    unless Flow.validRef ⟨id, 1⟩ do throw .malformed
    if let some r := m.inReplyTo? then
      unless r.protocol == o.ticket.protocol && r.message == m.flow && Flow.validRef ⟨r.registration, 1⟩ do
        throw .wrongTarget
    if let some r := m.replyTo? then
      let some request := s.program.flows.find? (·.declaration.target == m.flow) | throw .wrongTarget
      let some response := s.program.flows.find? (·.declaration.target == r.message) | throw .wrongTarget
      unless r.protocol == o.ticket.protocol && Flow.validRef ⟨r.registration, 1⟩ &&
          request.declaration.origin == response.declaration.destination &&
          request.declaration.destination == response.declaration.origin do throw .wrongTarget
    if let some old := s.history.find? fun prior => match prior.input with
        | .message priorMsg => priorMsg.id == id
        | .timeout => false then
      unless old.ticket == o.ticket && old.input == o.input do throw .conflict

private def advance (s : Instance) (o : Observation) (phase : Phase IR.Ref) : Except Rejection Instance := do
  unless o.ticket.position == s.history.size do throw .wrongTarget
  if o.timeMs < entered s || o.timeMs ≥ 2^63 then throw .clock
  let due ← s.deadline
  let next ← match o.input with
    | .timeout => do
      let some (_, next) := phase.timeout | throw .premature
      unless due.any (· ≤ o.timeMs) do throw .premature
      pure next
    | .message m => do
      let some (_, next) := phase.choices.find? (·.1 == m.flow) | throw .unexpected
      checkMessage s.program m.sender m.flow m.payload
      if let some address := m.replyTo? then
        let .enter name := next | throw .wrongTarget
        unless s.program.phases.any (fun p => p.name == name && p.choices.any (·.1 == address.message)) do
          throw .wrongTarget
      unless m.follows o.ticket.position s.history.back? do throw .wrongTarget
      if let some ref := phase.forwardFrom then
        let some prior := s.history.back? | throw .history
        let .message original := prior.input | throw .history
        unless original.flow == ref do throw .history
        unless original.payload == m.payload do throw .changedPayload
      if due.any (· < o.timeMs) then throw .late
      pure next
  let updated := { s with state := next, history := s.history.push o }
  if updated.ticket?.isSome then
    let _ ← updated.deadline
  return updated

/-- Check duplicates before deadlines. A retry of a winning input reuses
the original decision without advancing the clock. At the exact deadline
the first accepted observation wins, as in the process wait interpreter. -/
def Instance.accept (s : Instance) (o : Observation) : Except Rejection Instance := do
  checkIdentity s o
  if let some prior := s.history[o.ticket.position]? then
    if prior.input == o.input then return s
    throw .stale
  advance s o (← current s)

/-- A terminal decision is stable under every subsequent observation,
including replays of an earlier successful message. -/
theorem Instance.terminal_stable (s t : Instance) (o : Observation) (result : String)
    (terminal : s.state = .finish result) (accepted : s.accept o = .ok t) : t = s := by
  unfold Instance.accept at accepted
  cases h : checkIdentity s o with
  | error => simp [h, bind, Except.bind] at accepted
  | ok =>
    cases prior : s.history[o.ticket.position]? with
    | none => simp [h, prior, current, terminal, bind, Except.bind, throw] at accepted
    | some old =>
      by_cases eq : (old.input == o.input) = true <;>
        simp [h, prior, eq, bind, Except.bind, pure, Except.pure, throw] at accepted
      exact accepted.symm

/-- Store the full contract as a reference pin, plus the accepted prefix.
The store still owns integrity, atomicity and latest-prefix selection. -/
def Instance.save (s : Instance) : Lean.Json :=
  Lean.toJson (s.program, s.id, s.startedMs, s.history)

/-- Re-derive every decision. Reject wrong pins, reordered or repeated
observations and surplus state. No serialized successor is trusted. -/
def Program.restore (p : Program) (id : String) (snapshot : Lean.Json) : Except Rejection Instance := do
  let (pin, owner, start, history) ←
    (Lean.fromJson? (α := Lean.Json × String × Nat × Array Observation) snapshot).mapError
      fun _ => Rejection.history
  unless pin == Lean.toJson p && owner == id do throw .history
  let mut s ← p.start id start
  for o in history do
    unless s.ticket? == some o.ticket do throw .history
    s ← s.accept o
  unless s.save == snapshot do throw .history
  return s

end Cohesive.Protocol.Conversation
