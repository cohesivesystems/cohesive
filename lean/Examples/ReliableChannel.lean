import Std

/-!
# One direction of a live, ordered connection

The sender offers a finite batch once. Each datagram carries one abstract unit
(a byte, or an already framed message in the multiplexing study). Sequence
numbers never wrap. Reverse traffic consists solely of cumulative ACKs.
The simulator controls timing and loss but cannot manufacture traffic.
-/
namespace ReliableChannel

/-- The position identifies an occurrence even when values repeat. -/
structure Segment (α : Type) where
  /-- Zero-based position in the original batch. -/
  seq : Nat
  /-- Unmodified unit from that position. -/
  value : α
  deriving Repr, BEq

/-- Acknowledgements name the first position still missing at the receiver. -/
inductive Packet (α : Type) where
  /-- One forward transmission or retransmission. -/
  | data (segment : Segment α)
  /-- Reverse traffic acknowledging every position strictly below next. -/
  | ack (next : Nat)
  deriving Repr, BEq

/-- The delivered trace is observable. Only its length is needed for control. -/
structure Receiver (α : Type) where
  /-- Append-only observation of units released by the receiver. -/
  delivered : List α := []
  /-- Distinct positions held behind a gap, in arbitrary order. -/
  buffered : List (Segment α) := []
  deriving Repr, BEq

variable {α : Type}

/-- Release consecutive positions after closing a gap. Each release consumes
one buffered segment, so the initial buffer length suffices. -/
def Receiver.drain (r : Receiver α) : Nat → Receiver α
  | 0 => r
  | fuel + 1 =>
    match r.buffered.find? (·.seq == r.delivered.length) with
    | none => r
    | some s =>
      let rest := r.buffered.filter (·.seq != s.seq)
      drain ⟨r.delivered ++ [s.value], rest⟩ fuel

/-- Accept the next position, keep one copy ahead of a gap, ignore old data.
The caller emits a fresh ACK in all cases, including after a lost ACK. -/
def Receiver.receive (r : Receiver α) (s : Segment α) : Receiver α :=
  if s.seq = r.delivered.length then
    drain { r with delivered := r.delivered ++ [s.value] } r.buffered.length
  else if s.seq < r.delivered.length || r.buffered.any (·.seq == s.seq) then r
  else { r with buffered := s :: r.buffered }

/-- One live session. The sender owns the immutable batch passed to `step`
and only needs the cumulative ACK to find its oldest outstanding unit. -/
structure Session (α : Type) where
  /-- Next position to retransmit, or the batch length when complete. -/
  acknowledged : Nat := 0
  /-- State at the far end of the connection. -/
  receiver : Receiver α := {}
  /-- All in-flight copies, including delayed acknowledgements. -/
  wire : List (Packet α) := []
  deriving Repr, BEq

/-- Slots select in-flight packets in either direction. Choosing a later
slot delays earlier traffic. Stale selections have no effect. The timer
expires externally, without consulting a wall clock. -/
inductive Action where
  /-- Consume one packet and apply its receiver or sender transition. -/
  | deliver (slot : Nat)
  /-- Lose one in-flight copy. -/
  | drop (slot : Nat)
  /-- Copy a packet to the front without consuming the original. -/
  | duplicate (slot : Nat)
  /-- Fire the sender timer once, ignoring an already completed batch. -/
  | timeout
  deriving Repr, BEq

/-- Send an entire finite window. New packets subsequently enter at slot 0. -/
def start (sent : List α) : Session α :=
  { wire := sent.mapIdx fun seq value => .data ⟨seq, value⟩ }

/-- One deterministic network or timer event. An old ACK cannot rewind
the sender. Only the sender can retransmit data from the original batch. -/
def step (sent : List α) (c : Session α) : Action → Session α
  | .timeout =>
    match sent[c.acknowledged]? with
    | none => c
    | some v => { c with wire := .data ⟨c.acknowledged, v⟩ :: c.wire }
  | .drop i => { c with wire := c.wire.eraseIdx i }
  | .duplicate i =>
    match c.wire[i]? with
    | none => c
    | some p => { c with wire := p :: c.wire }
  | .deliver i =>
    match c.wire[i]? with
    | none => c
    | some (.ack next) =>
      { c with acknowledged := max c.acknowledged next, wire := c.wire.eraseIdx i }
    | some (.data s) =>
      let r := c.receiver.receive s
      { c with receiver := r, wire := .ack r.delivered.length :: c.wire.eraseIdx i }

/-- Replay a schedule from the initial transmission. -/
def run (sent : List α) (schedule : List Action) : Session α :=
  schedule.foldl (step sent) (start sent)

/-- A logical stream ID is scoped to this connection. -/
structure Frame (α : Type) where
  /-- Connection-local routing key. -/
  stream : Nat
  /-- Message visible on the selected stream. -/
  payload : α
  deriving Repr, BEq

/-- Read one stream from the shared ordered trace. -/
def demux (id : Nat) (frames : List (Frame α)) : List α :=
  frames.filterMap fun f => if f.stream = id then some f.payload else none

/-- A loss-free opportunity to retransmit, deliver that unit and return
its ACK. Any previously delayed packets remain in flight. -/
def retryRound : List Action := [.timeout, .deliver 0, .deliver 0]

end ReliableChannel
