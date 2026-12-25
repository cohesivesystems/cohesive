import Cohesive.Protocol.Endpoints
import Cohesive.Portable
import Cohesive.Syntax.Relation

/-! Standard endpoint programs. The surrounding interpreters own payloads,
buffer storage and exact replay comparison. These rows describe the control
observations and decisions for a single session or delivery key. -/
namespace Cohesive.Protocol
open Portable
open scoped Cohesive.Entity Cohesive.ExpressionSyntax Cohesive.TransitionSyntax Cohesive.RelationSyntax

namespace Ordered

/-- The cumulative send cursor and whether there is more input. -/
def Sender := entitySchema "ordered/sender" 1 {
  id : text, partition : text, next : integer, pending : flag
} identifiedBy id partitionedBy partition

/-- The receive cursor, membership observation and per-arrival decisions. -/
def Window := entitySchema "ordered/window" 1 {
  id : text, partition : text, next : integer, buffered : flag, release : flag, keep : flag
} identifiedBy id partitionedBy partition

/-- A sequence number addresses a payload held by the session. -/
abbrev Position := shape { seq : integer }

/-- The receiver reports its next missing position. -/
abbrev Cursor := shape { next : integer }

/-- Disposition of a segment or acknowledgement. -/
def Decision := enum "ordered/decision" 1 { advance, hold, ignore }

/-- Only a still-pending position can be retried. -/
def retry := relation fun s : Sender.schema.shape => {
  where s.pending
  select { seq := s.next }
}

/-- Decide how to update the reorder buffer. The window adapter releases
the consecutive suffix and updates the cursor before projecting the ACK. -/
def receive : Portable.Transition Window Position Decision :=
  transition "ordered/receive" 1 fun w packet => do
    if packet.seq == w.next then {
      set release := true
      set keep := false
      return .advance
    } else {
      set release := false
      if packet.seq <= w.next then {
        set keep := false
        return .ignore
      } else {
        set keep := w.buffered == false
        return .hold
      }
    }

/-- Delayed cumulative acknowledgements cannot rewind the sender. -/
def confirm : Portable.Transition Sender Cursor Decision :=
  transition "ordered/confirm" 1 fun s ack => do
    require s.next <= ack.next else .ignore
    set next := ack.next
    return .advance

/-- Both packet contracts follow from the transitions and projections. -/
def controls : Endpoints := {
  sender := Sender
  receiver := Window
  retry := retry
  receive := receive
  reply := mapping { next := source.next }
  confirm := confirm
}

end Ordered

namespace Outbox

/-- The sender observes whether a retained reply matches its pending input. -/
def Origin := entitySchema "outbox/origin" 1 {
  id : text, partition : text, pending : flag, exact : flag
} identifiedBy id partitionedBy partition

/-- The destination compares any retained entry before deciding to insert. -/
def Inbox := entitySchema "outbox/inbox" 1 {
  id : text, partition : text, occupied : flag, exact : flag, insert : flag, accepted : flag
} identifiedBy id partitionedBy partition

/-- A pending offer refers to the full invocation kept by the authority. -/
abbrev Offer := shape { pending : flag }

/-- The retained receipt travels with a positive acknowledgement. -/
abbrev Receipt := shape { accepted : flag }

/-- The destination owns acceptance. Only the origin owns retirement. -/
def Decision := enum "outbox/decision" 1 { store, replay, conflict, retire, ignore }

/-- No further offers once the exact receipt has been observed. -/
def retry := relation fun s : Origin.schema.shape => {
  where s.pending
  select { pending := s.pending }
}

/-- A replay must reuse the existing entry. A conflict cannot acknowledge. -/
def receive : Portable.Transition Inbox Offer Decision :=
  transition "outbox/receive" 1 fun inbox offer => do
    require offer.pending else .ignore
    if inbox.occupied then {
      set insert := false
      set accepted := inbox.exact
      if inbox.exact then { return .replay } else { return .conflict }
    } else {
      set insert := true
      set accepted := true
      return .store
    }

/-- A stale positive receipt cannot clear a different pending entry. -/
def confirm : Portable.Transition Origin Receipt Decision :=
  transition "outbox/confirm" 1 fun pending ack => do
    require ack.accepted && pending.exact else .ignore
    set pending := false
    return .retire

/-- The inbox reply reflects the decision made in this receive step. -/
def controls : Endpoints := {
  sender := Origin
  receiver := Inbox
  retry := retry
  receive := receive
  reply := mapping { accepted := source.accepted }
  confirm := confirm
}

end Outbox
end Cohesive.Protocol
