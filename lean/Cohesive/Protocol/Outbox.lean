import Cohesive.Protocol.Feedback
import Cohesive.Portable.RelationalFlow

/-!
# Outbox to inbox, one scoped delivery

The origin has already committed a pending invocation. The destination
atomically retains that invocation as one inbox entry before replying.
Executing the command or admitting a workflow is a later, separate cut.
-/
namespace Cohesive.Protocol.Outbox
open Portable.RelationalFlow (Invocation DeliveryKey)

/-- Confirmation carries the retained evidence. A conflict leaves the
origin pending and the previous inbox record intact. -/
inductive Reply where
  /-- Exact acceptance, including replay of a previously stored request. -/
  | stored (entry : Invocation)
  /-- Conflicting input for an occupied delivery slot. -/
  | conflict (key : DeliveryKey)

/-- One durable slot at each authority, indexed by the same delivery key.
The destination entry doubles as the receipt for inbox acceptance. -/
abbrev Transfer := Session (Option Invocation) (Option Invocation) Invocation Reply

/-- A captured entry can be retried even if the relay dies before its first send. -/
def start (pending : Invocation) : Transfer :=
  { sender := some pending, receiver := none }

/-- Forget ephemeral traffic and reload both durable slots. -/
def restart (c : Transfer) : Transfer := { c with wire := [] }

/-- The receiver accepts only the first write. Exact retries return the stored
entry. At the origin even a positive reply must match the complete input. -/
def feedback : Feedback (Option Invocation) (Option Invocation) Invocation Reply where
  retry := id
  receive retained request :=
    match retained with
    | none => (some request, .stored request)
    | some prior =>
      if prior.sameReplay request then (retained, .stored prior)
      else (retained, .conflict request.key)
  confirm pending ack :=
    match pending, ack with
    | some entry, .stored receipt => if entry.sameReplay receipt then none else pending
    | _, _ => pending

/-- Replay from a durable snapshot, including after an interruption. -/
def run := feedback.run

end Cohesive.Protocol.Outbox
