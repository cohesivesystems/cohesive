import Cohesive.Portable.JournalWire

/-!
# Responses from durable execution

These are observations after replay. Only a delivery can advance an
instance. A checkpoint can offer an immediately usable next delivery.
A timer or signal instead supplies an address awaiting an observation.
-/
namespace Cohesive.Portable.Wire.Journal
open Lean (ToJson FromJson Json toJson fromJson?)

/-- Serialized Wire.Layout pinned by an accepted request continuation. -/
abbrev ReplyLayout := Runtime.Payload

/-- The four pending effects exposed by a local schedule. The existing
protocol distinguishes them by request, event, signal or child identity. -/
inductive Pending where
  /-- Offer a typed request with the admitted receipt and decision cases. -/
  | request (key : String) (request : IR.Ref) (input : Object) (scope accept refuse : String)
      (receiptSchema : IR.Ref) (reply? : Option ReplyLayout := none)
  /-- Publish the accepted receipt. -/
  | event (key : String) (event : IR.Ref) (receipt : String)
  /-- Wait until the deadline, with explicit tie breaking and retention. -/
  | signal (key : String) (signal : IR.Ref) (dueAt : Int) (deliveryFirst : Bool) (retentionMs : Nat)
  /-- Invoke cleanup against a specific process and contract. -/
  | child (key : String) (child contract : IR.Ref) (receipt scope returned failed : String)
  deriving ToJson, FromJson

-- Preserve the original untagged object, without a second copy of the
-- effect name. Never resolve an ambiguous envelope by declaration order.
attribute [-instance] instToJsonPending instFromJsonPending
instance : ToJson Pending := ⟨fun p =>
  match instToJsonPending.toJson p with
  | .obj fields =>
    -- Lean derives literal argument names for inductive constructors. Match
    -- the optional structure field convention used by the generated codec.
    match fields.get? "request" with
    | some (.obj args) =>
      let body := args.erase "reply?"
      match args.get? "reply?" with
      | none | some .null => .obj body
      | some layout => .obj (body.insert "reply" layout)
    | _ => (fields.toList.head?.map Prod.snd).getD .null
  | _ => .null⟩
instance : FromJson Pending := ⟨fun j => do
  let [tag] := ["request", "event", "signal", "child"].filter (fun key => (j.getObjVal? key).isOk)
    | throw "expected one pending effect"
  if (j.getObjVal? "reply?").isOk then throw "unexpected pending field reply?"
  if tag != "request" && (j.getObjVal? "reply").isOk then throw "only requests have a reply layout"
  let body ← if tag == "request" then do
    let fields ← j.getObj?
    if fields.get? "reply" == some .null then throw "omit absent reply layout"
    pure (Json.obj ((fields.erase "reply").insert "reply?" (j.getObjValD "reply")))
  else pure j
  instFromJsonPending.fromJson? (Json.mkObj [(tag, body)])⟩

/-- Current state of a local schedule, derived from its accepted deliveries. -/
structure ScheduleStatus where
  /-- Schedule fingerprint. -/
  revision : String
  /-- Exact workflow target. -/
  workflow : IR.Ref
  /-- Instance addressed by the caller. -/
  «instance» : String
  /-- Current authored phase. -/
  phase : String
  /-- Terminal outcome or explicit null while running. -/
  outcome : Option String
  /-- Available effects in authored order. -/
  pending : List Pending
  /-- Count of accepted observations, including the initial request. -/
  version : Index
  deriving ToJson, FromJson

/-- A timed or signal wait cannot prescribe its own observation. -/
structure ResumeTarget where
  /-- Exact parent capture and batch. -/
  ticket : Ticket
  /-- Child row position. -/
  position : Index
  /-- Fingerprint of this occurrence and wait. -/
  registration : String
  deriving ToJson, FromJson

/-- Child results retain an explicit failure bit even on success. -/
structure ChildResult where
  /-- Terminal case of the child process. -/
  outcome : String
  /-- Whether the authored terminal represents failure. -/
  failed : Bool
  deriving ToJson, FromJson

/-- A child may be unstarted, suspended or finished. -/
structure ChildStatus where
  /-- Captured invocation. -/
  request : ChildRequest
  /-- Exact parent capture and batch. -/
  ticket : Ticket
  /-- Terminal result, present only after completion. -/
  result? : Option ChildResult := none
  /-- Bound suspension point. -/
  wait? : Option (Wait Int) := none
  /-- Address requiring an external observation. -/
  resume? : Option ResumeTarget := none
  /-- Immediately admissible delivery for an unstarted child or checkpoint. -/
  next? : Option Delivery := none
  deriving ToJson, FromJson

/-- Summary returned by an explicit compaction request. -/
structure Compaction where
  /-- Number of events covered by the checkpoint. -/
  covered : Nat
  /-- Number of retained resume receipts. -/
  receipts : Index
  /-- Event threshold for automatic compaction. -/
  interval : Index
  deriving ToJson, FromJson

/-- Public status of a partitioned parent after durable publication. -/
structure ParentStatus where
  /-- Application fingerprint. -/
  revision : String
  /-- Parent instance identity. -/
  «instance» : String
  /-- Completed batch count. -/
  completed : Index
  /-- Terminal case when complete. -/
  outcome? : Option String := none
  /-- Present only for a failed terminal. -/
  failed? : Option Bool := none
  /-- Eligible row positions for a nonterminal parent. -/
  positions? : Option (List Index) := none
  /-- Ordered current or most recently joined batch. -/
  children? : Option (List ChildStatus) := none
  /-- Immediately admissible parent or child delivery. -/
  next? : Option Delivery := none
  /-- Present when every unfinished child requires an observation. -/
  waiting? : Option Bool := none
  /-- Returned only by a compaction request. -/
  compaction? : Option Compaction := none
  /-- Projected row returned by an explicit read. -/
  read? : Option Object := none
  deriving ToJson, FromJson

end Cohesive.Portable.Wire.Journal
