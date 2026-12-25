import Cohesive.Portable.RuntimeWire
import Cohesive.Portable.RuntimeStatus

/-! The no-argument mode produces Rust codec fixtures. With arguments,
consume actual native replies in the unpacked SDK and check lossless decoding. -/
open Lean (Json toJson fromJson?)
open Cohesive.Portable.Wire.Runtime
open Cohesive.Portable.Wire

private def roundTrip (α : Type) [Lean.FromJson α] [Lean.ToJson α] (j : Json) : Except String Unit := do
  let value : α ← fromJson? j
  unless toJson value == j do throw s!"runtime reply changed on round trip: {j.compress}"

private def check (kind : String) (j : Json) : Except String Unit :=
  match kind with
  | "line" => roundTrip (LineReply Json) j
  | "problem" => do
    roundTrip (LineReply Problem) j
    let reply : LineReply Problem ← fromJson? j
    unless reply.status == reply.body.code.status do throw "problem status mismatch"
    if reply.body.error.trimAscii.isEmpty then throw "empty public message"
  | "schedule" => roundTrip Journal.ScheduleStatus j
  | "parent" => roundTrip Journal.ParentStatus j
  | "decision" => roundTrip (Decision Json (List Json) (Std.TreeMap String (Address String)) String) j
  | "issues" => roundTrip Issues j
  | "query" => roundTrip (QueryResult Json) j
  | _ => .error s!"unknown response kind {kind}"

private def vectors : Except String Json := do
  let command := Json.mkObj [("item", .str "λ"), ("quantity", toJson (-9223372036854775808 : Int))]
  let row : Object := .ofList [("sku", Json.str "λ")]
  let messages : List Message := [
    { method := "create" }, { method := "create", body? := some .null },
    ⟨"reserve", some "one", some "revision", some command⟩]
  for m in messages do roundTrip Message (toJson m)
  let request (reply : Option Json) : Journal.Pending :=
    .request "key" ⟨"req", 1⟩ {} "scope" "yes" "no" ⟨"receipt", 1⟩ reply
  let plain := toJson (request none)
  let layout := toJson [("distance", "integer")]
  let pending := [plain, toJson (request (some layout))]
  for effect in pending do roundTrip Journal.Pending effect
  let others : List Journal.Pending := [
    .event "key" ⟨"event", 1⟩ "receipt",
    .signal "key" ⟨"signal", 1⟩ 10 true 100,
    .child "key" ⟨"child", 1⟩ ⟨"contract", 1⟩ "receipt" "scope" "ok" "failed"]
  for effect in others do roundTrip Journal.Pending (toJson effect)
  let invalidPending := [
    plain.setObjVal! "reply" .null, plain.setObjVal! "reply?" .null,
    plain.setObjVal! "reply?" layout] ++
    others.map (fun effect => (toJson effect).setObjVal! "reply" layout)
  for effect in invalidPending do
    if (fromJson? (α := Journal.Pending) effect).isOk then
      throw s!"accepted malformed pending reply: {effect.compress}"
  let codes := [InputCode.required, .null, .type, .enum]
  let issues : Issues := ⟨[⟨"/lines/0/a~1b", .structural .required, "Supply a value."⟩], false⟩
  let lines : List (LineReply Json) := [
    ⟨toJson (Created.mk "one"), "rev", 201⟩,
    ⟨toJson (CommandResult.mk false "Unavailable"), "rev", 200⟩,
    ⟨toJson issues, "rev", 422⟩,
    ⟨toJson (Problem.mk .revisionMismatch ProblemCode.revisionMismatch.message), "rev", 412⟩,
    ⟨toJson (WorkflowResult.mk "Done" none), "rev", 200⟩,
    ⟨toJson (WorkflowResult.mk "Stopped" (some true)), "rev", 200⟩]
  let refs : Std.TreeMap String (Address String) :=
    .ofList [("sku", Address.mk "store/item" 7 "west" "λ")]
  let decision := Decision.mk true row [command] "Reserved" (some refs)
  let delta := Delta.mk true (∅ : Object) [command] "Reserved" (some refs)
  let layout : PreviewLayout := ⟨previewVersion,
    [("item", .text), ("quantity", .integer), ("ok", .flag)],
    [("sku", .cases ["λ", "μ"])], none, ["Reserved"], some true⟩
  roundTrip PreviewLayout (toJson layout)
  roundTrip (Delta Object (List Json) (Std.TreeMap String (Address String)) String) (toJson delta)
  let results : List (QueryResult Json) := [
    .rows [], .rows [toJson row, toJson row], .error (.semantic (.overflow "n")),
    .error (.semantic (.empty "min")), .error (.semantic (.cardinality "one" 2)),
    .error (.workLimit 10)]
  check "problem" (toJson lines[3])
  for result in results do check "query" (toJson result)
  return Json.mkObj [
    ("pending", toJson pending), ("invalidPending", toJson invalidPending),
    ("inputs", toJson codes),
    ("messages", toJson messages), ("lines", toJson lines), ("decision", toJson decision),
    ("delta", toJson delta), ("layout", toJson layout),
    ("preview", toJson (Preview.mk row command)), ("validated", toJson (Validated.mk command)),
    ("rejection", toJson (Rejection.mk "Unavailable")), ("queries", toJson results),
    ("snapshot", toJson (Snapshot.mk row (Json.mkObj [("items", toJson [row])]))),
    ("live", toJson (QueryRequest.mk row)),
    ("simulation", toJson (Simulation.mk "pin" ⟨1, 2, 3, 4, 5, 6, 7⟩ (QueryResult.rows [toJson row])))]

def main (paths : List String) : IO Unit := do
  if paths.isEmpty then IO.println (← IO.ofExcept vectors).compress
  for path in paths do
    let captures : List (String × Json) ← IO.ofExcept <| Json.parse (← IO.FS.readFile path) >>= fromJson?
    for (kind, reply) in captures do IO.ofExcept (check kind reply)
