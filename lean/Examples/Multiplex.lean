import Cohesive.Protocol
import Cohesive.Syntax.Flow

/-! Two logical streams share one ordered carrier. The data trace and
channel assessments use the same connection and failure assumptions. -/
namespace Multiplex
open Cohesive.Protocol Cohesive.Protocol.Ordered Cohesive Cohesive.Portable Cohesive.Portable.InteractionGraph

/-- Two equal sends on stream 1 are distinct occurrences. -/
def frames : List (Frame Int) := [⟨1, 7⟩, ⟨3, 9⟩, ⟨1, 7⟩, ⟨3, 10⟩]

/-- Lose the first frame. Deliver the last frame first, then two copies
of the second and finally the third. Leave the stale ACKs in flight. -/
def gap : List Action :=
  [.drop 0, .deliver 2, .duplicate 1, .deliver 0, .deliver 2, .deliver 3]

/-- Close the hole and lose the resulting cumulative ACK. -/
def lostAck := gap ++ [.timeout, .deliver 0, .drop 0]

/-- Recover the ACK, then process a delayed old ACK and a duplicate. -/
def recovered := lostAck ++ [.timeout, .deliver 0, .duplicate 0, .deliver 0, .deliver 1, .deliver 0]

/-- Split first, then simulate one session per stream. Stream 3 receives
its two frames in reverse order without waiting for stream 1. -/
def separate : List Int × List Int :=
  let first := run (demux 1 frames) [.drop 0, .deliver 0]
  let third := run (demux 3 frames) [.deliver 1, .duplicate 1, .deliver 0, .deliver 1]
  (first.receiver.delivered, third.receiver.delivered)

/-- The network can drop or duplicate packets in either direction. -/
def datagrams : Channel := {
  target := ⟨"study/datagrams", 1⟩
  variants := [{ target := ⟨"study/lossy", 1⟩, evidence := ⟨"study/packet-integrity", 1⟩
                 facilities := [.scopedDelivery] }]
}

/-- A session uses the same network configuration for segments and ACKs. -/
def packets : Protocol.Route := ⟨datagrams.target, ⟨"study/lossy", 1⟩⟩

/-- No progress premise is required for safety. -/
def sequenced : Protocol := {
  target := ⟨"study/arbitrary-loss", 1⟩
  data := packets
  feedback := packets
  rule := .ordered
}

/-- Eventual clean rounds additionally permit confirmed delivery. -/
def reliable : Protocol := { sequenced with
  target := ⟨"study/clean-rounds", 1⟩, progress := some ⟨"study/recover", 1⟩ }

/-- Identity of the composed ordered channel. -/
def network : IR.Ref := ⟨"study/multiplex", 1⟩

/-- The compiler derives both profiles from the same rule. -/
def carrier := Protocol.compile network [.native datagrams] [sequenced, reliable]

private def client : Computation := {
  node := .operator ⟨"study/client", 1⟩
  outputs := #[{ boundary := .value, payload := some integer }]
}

private def server (id : Nat) : Computation := {
  node := .operator ⟨s!"study/stream/{id}", 1⟩
  inputs := #[{ boundary := .value, payload := some integer }]
}

/-- Both destinations consume integer messages from the same client. -/
def directions (needs : Flow.Requirements) := flows {
  "study/delivery/1" 1 from client.node to (server 1).node needs
  "study/delivery/3" 1 from client.node to (server 3).node needs
}

/-- Inspect a single stream or a group with the standard channel matcher. -/
def assess (ds : List Flow.Declaration) : Except String Channel.Report := do
  let linked ← Flow.link ⟨"study/app", 1⟩ #[client, server 1, server 3] ds
    |>.mapError (Lean.toJson · |>.compress)
  let plan ← carrier.mapError (Lean.toJson · |>.compress)
  (plan.channel.assess linked).mapError (Lean.toJson · |>.compress)

/-- Require both progress and duplicate suppression at the receiving port. -/
def orderedDelivery : Flow.Requirements := { delivery := .protocolExactlyOnce, ordering := .total }

/-- Show the receiver and sender views at each fault boundary. -/
def inspect : IO Unit := do
  for (label, actions) in [("gap", gap), ("lost ACK", lostAck), ("recovered", recovered)] do
    let c := reliable.rule.run (Frame Int) frames actions
    let visible := c.receiver.delivered
    let progress := s!"{label} | buffered {c.receiver.buffered.length} | ACK {c.sender}"
    IO.println s!"{progress} | stream 1 {demux 1 visible} | stream 3 {demux 3 visible}"
  IO.println s!"separate sessions | stream 1 {separate.1} | stream 3 {separate.2}"
  let ds := directions orderedDelivery
  for routes in [ds.take 1, ds] do
    let report ← IO.ofExcept (assess routes)
    IO.println (Lean.toJson report).pretty

end Multiplex
