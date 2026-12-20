import Cohesive.Protocol.Controls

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

open scoped Cohesive.ExpressionSyntax

/-- The receiver accepts only the first write. Exact retries return the stored
entry. At the origin even a positive reply must match the complete input. -/
def feedback : Feedback (Option Invocation) (Option Invocation) Invocation Reply where
  retry pending :=
    let row : Record Origin.schema.shape :=
      row{ id := "origin", partition := "slot", pending := pending.isSome, exact := false }
    if (controls.retry.apply row).isSome then pending else none
  receive retained request :=
    let (row, ack) := controls.feedback.receive
      row{ id := "inbox", partition := "slot", occupied := retained.isSome,
           exact := retained.any (·.sameReplay request), insert := false, accepted := false }
      row{ pending := true }
    let stored := if (path% insert : Path Inbox.schema.shape flag).read row then some request
      else retained
    match stored, ack.1 with
    | some entry, true => (stored, .stored entry)
    | _, _ => (stored, .conflict request.key)
  confirm pending ack :=
    let (accepted, matchesEntry) := match ack with
      | .stored receipt => (true, pending.any (fun i : Invocation => i.sameReplay receipt))
      | .conflict _ => (false, false)
    let row := controls.feedback.confirm
      row{ id := "origin", partition := "slot", pending := pending.isSome, exact := matchesEntry }
      row{ accepted := accepted }
    if (path% pending : Path Origin.schema.shape flag).read row then pending else none

/-- Replay from a durable snapshot, including after an interruption. -/
def run := feedback.run

end Cohesive.Protocol.Outbox
