import Cohesive.Portable.Process
import Cohesive.Portable.PlacementWire
import Cohesive.Portable.RuntimeWire
import Lean.Data.Json.FromToJson.Extra

/-!
# Durable execution records

The schedule journal records inputs. The application journal additionally
retains ordered query rows and the consequences of each committed activation.
Rust must derive those consequences again from the pinned application.
Fields are in persisted order, including the tuples used in receipt hashes.
-/
namespace Cohesive.Portable.Wire.Journal
open Lean (Json ToJson FromJson toJson fromJson?)
open IR.Process (WaitObservation)

/-- Opaque until the exact operation resolves its schema. -/
abbrev Object := Runtime.Object

/-- Zero-based positions and counts must fit the executing host's address space. -/
abbrev Index := Nat

/-- A finite serial task observes just one branch choice. Full command
decisions remain in the atomic receipt store. The deployment pin and input
identify the meaning of every task slot. -/
structure SerialObservation where
  /-- Optional selected scalar or projected record, validated against the pinned slot. -/
  value? : Option Runtime.Payload := none
  /-- Compiled once per occurrence in the admitted serial workflow. -/
  slot : Index
  /-- Task decision, or whether the enclosing block committed. -/
  passed : Bool
  /-- An atomic block owns one indivisible sequence of observed task branches.
  When present, slot indexes the block in the pinned workflow. -/
  scope? : Option (List (Index × Bool)) := none
  deriving ToJson, FromJson, BEq

/-- Changing the persisted slot convention requires a new deployment pin. -/
def serialFormat := "serial-observations/1"

/-- Scoped deployments require atomic publication of decisions with entity writes. -/
def scopedFormat := "serial-scopes/1"

/-- Observed inputs, classified into schedule edges only during replay. -/
inductive Action where
  /-- Start with the original request. -/
  | start : Object → Action
  /-- A successful settlement requires a receipt. A refusal carries none. -/
  | settle («case» : String) (receipt : Option String)
  /-- The opaque receipt remains separate from the contract-checked reply. -/
  | replied («case» receipt : String) (value : Runtime.Payload)
  /-- Notification acknowledged. -/
  | published
  /-- A signal under the declared contract, with absolute millisecond time. -/
  | delivered (contract : IR.Ref) («at» : Int)
  /-- An explicit deadline observation in milliseconds. -/
  | clock : Int → Action
  /-- Request cancellation of outstanding work. -/
  | cancel
  /-- Report the authored cleanup result. -/
  | finalize : String → Action
  deriving ToJson, FromJson

/-- One accepted delivery. Its ID is unique within a schedule instance. -/
structure Record where
  /-- Stable retry identity. -/
  id : String
  /-- The input, without any derived successor. -/
  action : Action
  deriving ToJson, FromJson

/-- The first schedule delivery may omit its revision. -/
structure ScheduleDelivery where
  /-- Expected schedule artifact digest. -/
  revision : Option String
  /-- Proposed observation. -/
  record : Record
  deriving ToJson, FromJson

/-- The entire schedule log belongs to one instance and revision. -/
structure ScheduleJournal where
  /-- Pinned schedule digest. -/
  revision : String
  /-- Instance selected by the journal path. -/
  «instance» : String
  /-- Observations in acceptance order, starting with the request. -/
  history : List Record
  deriving ToJson, FromJson

/-- Physical profile and identity domain retained for all capture and wait IDs. -/
def originalFormat := "keyed-batches-v1"

/-- Physical profile with a sealed checkpoint and an ordered tail. -/
def compactedFormat := "keyed-batches-v2"

/-- A local wait binds a deadline slot during planning and an absolute
millisecond time in history. The application supplies all successors. -/
inductive Wait (D : Type) where
  /-- Commit before the next activation. -/
  | checkpoint (next : String)
  /-- Wait for an explicit clock observation. -/
  | timer (dueAt : D) (next : String)
  /-- Wait for a signal or deadline under the admitted policy. -/
  | signal (contract : IR.Ref) (dueAt : D) (retentionMs : Nat) (received expired : String)
  deriving ToJson, FromJson

/-- Input of one invocation on a keyed workflow endpoint. -/
structure Start where
  /-- Published JSON Lines method. -/
  method : String
  /-- Inputs checked against the linked operation. -/
  body : Object
  deriving ToJson, FromJson

/-- A dispatch belongs to a single captured result. -/
structure Ticket where
  /-- Parent identity including the frozen rows. -/
  capture : String
  /-- Batch index in the deterministic schedule. -/
  batch : Index
  deriving ToJson, FromJson

/-- Requests to the journal adapter. A resume can only offer evidence
for one registered occurrence. It cannot supply an outcome or a write. -/
inductive Delivery where
  /-- Seal the verified prefix. -/
  | compact
  /-- Capture the workflow's query result once. -/
  | start : Start → Delivery
  /-- Commit inline work or dispatch a batch. -/
  | advance : Ticket → Delivery
  /-- Start one child. -/
  | execute (ticket : Ticket) (position : Index)
  /-- Start the remaining unstarted members of one batch. -/
  | drain : Ticket → Delivery
  /-- Offer one observation for the specified wait. -/
  | resume (ticket : Ticket) (position : Index) (registration : String) (observation : WaitObservation)
  /-- Inspect an exposed point projection after replay. -/
  | read (method id : String)
  deriving ToJson, FromJson

/-- Immutable evidence for the initial query. Replay never queries again. -/
structure Registration where
  /-- Parent process identity. -/
  «instance» : String
  /-- Original invocation. -/
  request : Start
  /-- Ordered observations including repeated rows. -/
  rows : List Json
  /-- Digest binding the instance, pins, request and rows. -/
  capture : String
  deriving ToJson, FromJson

/-- Reconstructed from the frozen row and exact child contract. -/
structure ChildRequest where
  /-- Original row position. -/
  position : Index
  /-- Exact child process identity. -/
  target : IR.Ref
  /-- Payload checked against the target's declared input. -/
  input : Json
  deriving ToJson, FromJson

/-- A completed child retains both the outcome token and failure flag.
A suspended child retains the bound wait. -/
inductive ChildStep where
  /-- Terminal return or failure. -/
  | returned : String → Bool → ChildStep
  /-- A registered wait with bound deadlines. -/
  | waiting : Wait Int → ChildStep
  deriving ToJson, FromJson

/-- Flat three-element tuple in the original event format. -/
structure Reply where
  /-- Original row position. -/
  position : Index
  /-- Authored result token. -/
  outcome : String
  /-- Whether the child failed. -/
  failed : Bool

instance : ToJson Reply := ⟨fun r =>
  .arr #[toJson r.position, toJson r.outcome, toJson r.failed]⟩

instance : FromJson Reply := ⟨fun value => do
  let .arr #[position, outcome, failed] := value | throw "expected a three-element child reply"
  return ⟨← fromJson? position, ← fromJson? outcome, ← fromJson? failed⟩⟩

/-- One atomic child activation. Absent extensions preserve the pre-wait format. -/
structure Resolution where
  /-- Parent process identity. -/
  «instance» : String
  /-- Dispatch identity. -/
  ticket : Ticket
  /-- Null selects all unstarted members. -/
  position : Option Index
  /-- Finished children in activation order. -/
  replies : List Reply
  /-- New waits, omitted when none were registered. -/
  waits? : Option (List (Index × Wait Int))
  /-- Accepted wait ID and observation, omitted for an initial activation. -/
  resume? : Option (String × WaitObservation)
  /-- Parent outcome and failure flag after joining, or null. -/
  result : Option (String × Bool)
  deriving ToJson, FromJson

/-- Application events across all instances in commit order. -/
inductive Event where
  /-- First committed observation. -/
  | registered : Registration → Event
  /-- A batch of reconstructed child calls. -/
  | dispatched («instance» : String) (ticket : Ticket) (requests : List ChildRequest)
  /-- Child returns and suspensions, optionally following a resume. -/
  | resolved : Resolution → Event
  /-- Inline batch and its optional terminal outcome. -/
  | committed («instance» : String) (ticket : Ticket) (positions : List Index) (result : Option (String × Bool))
  deriving ToJson, FromJson

/-- Retained progress at a verified prefix boundary. -/
inductive Cursor where
  /-- Only the capture has committed. -/
  | initial
  /-- Completed inline batch count and optional parent exit. -/
  | «inline» (completed : Index) (exit : Option (String × Bool))
  /-- Last dispatched batch, with each child's step and last observed millisecond. -/
  | children (batch : Index) (steps : List (Option ChildStep × Option Int))
  deriving ToJson, FromJson

/-- Existing entity row changed from the exact application seed. -/
structure Change where
  /-- Root index in the pinned application. -/
  root : Index
  /-- Partition and row identity. -/
  key : String × String
  /-- Row decoded under the pinned entity contract. -/
  state : Object
  deriving ToJson, FromJson

/-- Sealed replacement for a fully replayed event prefix. -/
structure Checkpoint where
  /-- Number of events folded into the prefix across all compactions. -/
  covered : Nat
  /-- Original captures and restart cursors, in registration order. -/
  instances : List (Registration × Cursor)
  /-- Changed rows in canonical root and key order. -/
  changes : List Change
  /-- Sorted wait identities and accepted delivery digests. -/
  receipts : List (String × String)
  /-- Seal binding the prefix to the exact revision and physical pins. -/
  digest : String
  deriving ToJson, FromJson

/-- A single atomic application journal, shared by all its instances. -/
structure History where
  /-- Physical profile consistent with checkpoint presence. -/
  format : String
  /-- Digest of the repository projection after the full tail. -/
  projection : String
  /-- Exact application deployment pin. -/
  revision : String
  /-- Physical query plan pins keyed by query identity. -/
  pins : Placement.QueryPins
  /-- Only the compacted profile contains a sealed prefix. -/
  checkpoint? : Option Checkpoint
  /-- Ordered tail after the checkpoint, or all events on the original profile. -/
  events : List Event
  deriving ToJson, FromJson

end Cohesive.Portable.Wire.Journal
