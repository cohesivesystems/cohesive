import Std

/-!
# Reference semantics for a protocol with feedback

One timer belongs to the sender. A receive transition can produce one
reply, which the scheduler must explicitly deliver before the sender
can act on it. A step never recursively executes the reverse direction.
-/
namespace Cohesive.Protocol

/-- Data and feedback have independent types and share one fault schedule. -/
inductive Packet (Data Ack : Type) where
  /-- One forward transmission or retransmission. -/
  | data (value : Data)
  /-- A response generated at the receiver. -/
  | ack (value : Ack)
  deriving Repr, BEq

/-- A snapshot of both endpoints and the network between them. -/
structure Session (Sender Receiver Data Ack : Type) where
  /-- Local sender state, updated only by delivered feedback. -/
  sender : Sender
  /-- Local receiver state, updated only by delivered data. -/
  receiver : Receiver
  /-- Delayed packets and all their copies, newest first after initialization. -/
  wire : List (Packet Data Ack) := []
  deriving Repr, BEq

/-- A deterministic schedule can delay, lose or duplicate either direction.
It cannot manufacture payloads. Missing slots have no effect. -/
inductive Action where
  /-- Consume one packet and run the corresponding endpoint. -/
  | deliver (slot : Nat)
  /-- Remove one in-flight copy. -/
  | drop (slot : Nat)
  /-- Copy one packet to the front. -/
  | duplicate (slot : Nat)
  /-- The sender timer expired. Clock and retry policy live outside the protocol. -/
  | timeout
  deriving Repr, BEq

/-- Executable interpretation of a feedback rule. Only the interpreter
contains functions. The portable declaration names the rule and its evidence. -/
structure Feedback (Sender Receiver Data Ack : Type) where
  /-- Find the next outstanding transmission, if any. -/
  retry : Sender → Option Data
  /-- Consume data and return an updated receiver and its typed reply. -/
  receive : Receiver → Data → Receiver × Ack
  /-- Apply a reply to the sender. -/
  confirm : Sender → Ack → Sender

variable {S R D A : Type}

/-- Inject one event. Generated traffic must survive another delivery step. -/
def Feedback.step (f : Feedback S R D A) (c : Session S R D A) : Action → Session S R D A
  | .timeout =>
    match f.retry c.sender with
    | none => c
    | some d => { c with wire := .data d :: c.wire }
  | .drop i => { c with wire := c.wire.eraseIdx i }
  | .duplicate i =>
    match c.wire[i]? with
    | none => c
    | some p => { c with wire := p :: c.wire }
  | .deliver i =>
    match c.wire[i]? with
    | none => c
    | some (.ack a) => { c with sender := f.confirm c.sender a, wire := c.wire.eraseIdx i }
    | some (.data d) =>
      let reply := f.receive c.receiver d
      { c with receiver := reply.1, wire := .ack reply.2 :: c.wire.eraseIdx i }

/-- Replay from any explicit snapshot without ambient time or randomness. -/
def Feedback.run (f : Feedback S R D A) (c : Session S R D A) (actions : List Action) :=
  actions.foldl f.step c

/-- A clean opportunity to retry one pending item and deliver its reply. -/
def retryRound : List Action := [.timeout, .deliver 0, .deliver 0]

end Cohesive.Protocol
