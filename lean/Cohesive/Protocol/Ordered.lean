import Cohesive.Protocol.Controls

/-!
# One direction of a live, ordered connection

The sender offers a finite batch once. Each datagram carries one abstract unit
(a byte, or an already framed message in the multiplexing study). Sequence
numbers never wrap. Reverse traffic consists solely of cumulative ACKs.
The simulator controls timing and loss but cannot manufacture traffic.
-/
namespace Cohesive.Protocol.Ordered

/-- The position identifies an occurrence even when values repeat. -/
structure Segment (α : Type) where
  /-- Zero-based position in the original batch. -/
  seq : Nat
  /-- Unmodified unit from that position. -/
  value : α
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

open scoped Cohesive.ExpressionSyntax

/-- Observe the current cursor and membership of the incoming position. -/
def Receiver.window (r : Receiver α) (buffered : Bool) : Record Window.schema.shape :=
  row{ id := "window", partition := "session", next := (r.delivered.length : Int),
       buffered := buffered, release := false, keep := false }

/-- Apply the authored disposition to the payload buffer. Project the ACK
only after releasing any newly contiguous suffix. -/
def Receiver.receive (r : Receiver α) (s : Segment α) : Receiver α :=
  let row := Endpoints.react controls.receive.action
    (r.window (r.buffered.any (·.seq == s.seq))) row{ seq := (s.seq : Int) }
  if (path% release : Path Window.schema.shape flag).read row then
    drain { r with delivered := r.delivered ++ [s.value] } r.buffered.length
  else if (path% keep : Path Window.schema.shape flag).read row then
    { r with buffered := s :: r.buffered }
  else r

/-- Cumulative ACKs name the next missing sequence position. -/
abbrev Connection (α : Type) := Session Nat (Receiver α) (Segment α) Nat

/-- Send the finite window once, including repeated values at distinct positions. -/
def start (sent : List α) : Connection α :=
  { sender := 0, receiver := {}, wire := sent.mapIdx fun seq value => .data ⟨seq, value⟩ }

/-- Resend the oldest unacknowledged segment. The receiver replies even
to duplicates. A delayed cumulative ACK cannot rewind the sender. -/
def feedback (sent : List α) : Feedback Nat (Receiver α) (Segment α) Nat where
  retry n := do
    let packet ← controls.retry.apply
      row{ id := "sender", partition := "session", next := (n : Int), pending := sent[n]?.isSome }
    let seq := packet.1.toNat
    return ⟨seq, ← sent[seq]?⟩
  receive r s :=
    let next := r.receive s
    (next, (controls.reply.apply (next.window false)).1.toNat)
  confirm n ack :=
    let row := controls.feedback.confirm
      row{ id := "sender", partition := "session", next := (n : Int), pending := sent[n]?.isSome }
      row{ next := (ack : Int) }
    ((path% next : Path Sender.schema.shape integer).read row).toNat

/-- Replay a live session, using the same immutable batch for every timeout. -/
def run (sent : List α) := (feedback sent).run (start sent)

/-- Carry the next outer packet through a fresh ordered session, then
retire the session. Forward only visible data. Transport ACKs never reach
the outer sender. An incomplete transfer models loss at teardown. -/
def carry {S R D A : Type} (outer : Feedback S R D A) (state : Session S R D A)
    (schedule : List Action) : Session S R D A :=
  match state.wire with
  | [] => state
  | packet :: rest =>
    match (run [packet] schedule).receiver.delivered with
    | [] => { state with wire := rest }
    | visible :: _ => outer.step { state with wire := visible :: rest } (.deliver 0)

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

end Cohesive.Protocol.Ordered
