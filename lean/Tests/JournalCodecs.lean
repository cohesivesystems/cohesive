import Cohesive.Portable.JournalWire
import Cohesive.Portable.FrameWire

/-! Codec tests only. Synthetic pins below exercise shape and encoding.
With file arguments, read actual Rust journals after successful replay. -/
open Lean (Json toJson fromJson?)
open Cohesive.Portable Cohesive.Portable.Wire.Journal

private def signal : IR.Ref := ⟨"warehouse/scan", 2⟩
private def input : Wire.Journal.Object := .ofList [("sku", .str "λ"), ("dueAt", toJson 20)]

private def vectors : Json := Id.run do
  let request : Start := ⟨"pack", input⟩
  let registration : Registration := ⟨"order", request, [toJson input], "capture"⟩
  let ticket : Ticket := ⟨registration.capture, 0⟩
  let observation : IR.Process.WaitObservation := .delivered signal 20
  let cut : Wait Int := .checkpoint "open"
  let timer : Wait Int := .timer (-1) "scan"
  let wait : Wait Int := .signal signal 20 86400000 "received" "expired"
  let actions : List Action := [.start input, .settle "ok" (some "receipt"), .published,
    .delivered signal 20, .settle "no" none, .cancel, .finalize "closed", .clock (-9223372036854775808)]
  let records : List Wire.Journal.Record := actions.zipIdx.map fun (action, i) => ⟨toString i, action⟩
  let deliveries : List Delivery := [.start request, .advance ticket, .execute ticket 0,
    .drain ticket, .resume ticket 0 "cut" .activate, .resume ticket 0 "open" (.clock 10),
    .resume ticket 0 "signal" observation, .read "summary" "order", .compact]
  let child : ChildRequest := ⟨0, ⟨"warehouse/verify", 1⟩, toJson input⟩
  let events : List Event := [.registered registration, .dispatched "order" ticket [child],
    .resolved ⟨"order", ticket, none, [], some [(0, cut)], none, none⟩,
    .resolved ⟨"order", ticket, some 0, [], some [(0, timer)], some ("cut", .activate), none⟩,
    .resolved ⟨"order", ticket, some 0, [], some [(0, wait)], some ("open", .clock 10), none⟩,
    .resolved ⟨"order", ticket, some 0, [⟨0, "done", false⟩], none,
      some ("signal", observation), some ("ok", false)⟩,
    .committed "inline" ticket [0] none]
  let history : History := ⟨originalFormat, "state", "app", .ofList [("query", "plan")], none, events⟩
  let cursors : List Cursor := [.initial, .inline 2 (some ("declined", true)),
    .children 1 [(none, none), (some (.waiting wait), some 10), (some (.returned "done" false), some 20)]]
  let checkpoint : Checkpoint := ⟨32, cursors.map fun c => (registration, c),
    [⟨0, ("west", "order"), input⟩], [("cut", "receipt")], "seal"⟩
  let compacted := { history with format := compactedFormat, checkpoint? := some checkpoint, events := [] }
  return Json.mkObj [
    ("schedule", toJson (ScheduleJournal.mk "revision" "sample" records)),
    ("offer", toJson (ScheduleDelivery.mk none ⟨"start", .start input⟩)),
    ("deliveries", toJson deliveries), ("original", toJson history), ("compacted", toJson compacted)]

private def checkJournal (source : String) : Except String Unit := do
  let envelope : Wire.ArtifactEnvelope Json ← fromJson? (← Json.parse source)
  let value := envelope.model
  let restored ← if (value.getObjVal? "format").isOk then do
      let h : History ← fromJson? value
      unless h.format == (if h.checkpoint?.isSome then compactedFormat else originalFormat) do
        throw "journal profile mismatch"
      pure (toJson h)
    else do
      let j : ScheduleJournal ← fromJson? value
      pure (toJson j)
  unless restored == value do throw "journal changed on round trip"

def main (paths : List String) : IO Unit := do
  if paths.isEmpty then IO.println vectors.compress
  for path in paths do IO.ofExcept (checkJournal (← IO.FS.readFile path))
