import Examples.Tender

/-! Local mailbox confirmation cuts over a single global history. -/
open Cohesive Cohesive.Portable Cohesive.Protocol Cohesive.Protocol.Conversation Freight
open scoped Cohesive.ExpressionSyntax
open Lean (Json toJson)

private def check (before : Mailbox) (reply : SyncReply) : Json :=
  let expected := match before.confirm reply with
    | .ok m => Json.mkObj [("after", toJson m)]
    | .error e => Json.mkObj [("error", toJson e)]
  Json.mkObj [("before", toJson before), ("reply", toJson reply), ("expected", expected)]

private def vectors : Except String Json := do
  let program ← (tender.bind (·.compile)).mapError (toJson · |>.compress)
  let d ← program.deploy (.postgres "journal")
  let roles : List (IR.Ref × Wire.Runtime.SubscriptionStore) :=
    [(Freight.carrier, .postgres "remote"), (broker, .sqlite "local")]
  let bound ← d.withMailboxes roles
  unless toJson bound == toJson (← d.withMailboxes roles.reverse) do throw "noncanonical order"
  for (role, store, reason) in [
      (broker, Wire.Runtime.SubscriptionStore.sqlite "other", "protocol.duplicateRole"),
      (manager, .sqlite "journal", "protocol.sharedResource"),
      (manager, .sqlite "remote", "protocol.sharedResource"),
      (manager, .sqlite "bad-name", "protocol.invalidResource"),
      ({ manager with revision := 2 }, .sqlite "other", "protocol.unknownRole")] do
    let .error e := bound.withMailboxes [(role,store)] | throw "accepted invalid binding"
    unless e == reason do throw e
  let initial ← (program.start "t1" 10).mapError (toJson · |>.compress)
  let poll : SyncRequest := ⟨"pin", "t1", broker, none⟩
  let (_, empty) ← initial.exchange poll 10
  let ready ← Mailbox.confirm {} empty
  let queued ← ready.choose offer "quote" row{ cents := 20000 }
  let request := { poll with pending? := queued.pending? }
  let (sent, ack) ← initial.exchange request 20
  let (_, retry) ← sent.exchange request 30
  unless ack == retry do throw "redelivery changed receipt"
  let confirmed ← queued.confirm ack
  let (_, current) ← sent.exchange poll 30
  let (_, waiting) ← sent.exchange { poll with role := Freight.carrier } 30
  let carrierBox ← (← Mailbox.confirm {} waiting).choose counter "reply" row{ cents := 21000 }
  let some ticket := waiting.view.ticket? | throw "missing decision"
  let some deadline := waiting.view.deadlineMs? | throw "missing deadline"
  let expired ← (sent.accept ⟨ticket, deadline, .timeout⟩).mapError (toJson · |>.compress)
  let (_, stale) ← expired.exchange { waiting.request with pending? := carrierBox.pending? } deadline
  let conflict ← (← Mailbox.confirm {} waiting).choose counter "quote" row{ cents := 21000 }
  let (_, collision) ← sent.exchange { waiting.request with pending? := conflict.pending? } deadline
  let cases := [
    check {} empty, check queued empty, check queued ack, check confirmed retry,
    check confirmed current, check confirmed empty, check carrierBox stale, check conflict collision,
    check queued { ack with view.messages := #[] }, check queued { ack with rejection? := some .stale },
    check queued { ack with request.pin := "wrong" }, check queued { ack with request.pending? := none },
    check confirmed { current with view.messages := #[] },
    check ready { empty with view.send := [] },
    check queued { ack with rejection? := some .clock }]
  return Json.mkObj [("program", toJson bound), ("cases", toJson cases)]

def main : IO Unit := do
  IO.println (← IO.ofExcept vectors).compress
