import Cohesive.Relations.Plan
import Cohesive.Portable.DiagnosticWire

/-!
# Runtime messages

The endpoint or query plan supplies the payload schema. These contracts
describe the surrounding protocol, including the difference between a
missing input and JSON null. Transport status is independent of the domain
outcome. HTTP carries the revision in a header and JSON Lines carries it
alongside the response body.
-/

namespace Cohesive.Portable.Wire.Runtime
open Lean (Json ToJson FromJson toJson fromJson?)

/-- A value awaiting validation against a linked operation. -/
abbrev Payload := Json

/-- An object whose field types are supplied by a linked shape. -/
abbrev Object := Std.TreeMap String Json

/-- Direct rooted refresh. Supply at least one complete logical row. -/
structure RootedChange where
  /-- Logical root or child collection in the mapping. -/
  input : String
  /-- Required for updates and deletes, omitted on insert. -/
  before? : Option Payload := none
  /-- Required for updates and inserts, omitted on delete. -/
  after? : Option Payload := none
  deriving ToJson

/-- Offline routing for one change, before resolving any reverse dependencies. -/
structure RootedImpact where
  /-- Distinct identities in before/after order. -/
  keys : List String
  /-- When present, keys name this lookup's targets. Otherwise they name roots. -/
  lookup? : Option String := none
  deriving ToJson

/-- Durable progress of a private rooted generation. -/
structure RootedCheckpoint where
  /-- Opaque identifier preserved across retries and promotion. -/
  generation : String
  /-- Last committed root. Absent until the first page commits. -/
  lastRoot? : Option String := none
  /-- Inputs pinned to indexed current owners for this generation, if requested. -/
  sourceLookups? : Option (List String) := none
  deriving ToJson

/-- One consistent observation of publication and rebuild progress. -/
structure RootedStatus where
  /-- Named view instance. -/
  name : String
  /-- Exact artifact digest identifying this projection and placement. -/
  revision : String
  /-- Generation visible to point reads, absent before first publication. -/
  published? : Option String := none
  /-- Private build, present alongside the published ID during replacement. -/
  pending? : Option RootedCheckpoint := none
  /-- Inputs pinned to indexed current owners for this generation, if requested. -/
  sourceLookups? : Option (List String) := none
  deriving ToJson

/-- HTTP uses this header for the optional request pin and actual response revision. -/
def revisionHeader := "x-cohesive-revision"

/-- One JSON Lines invocation. Keys and arguments remain separate. -/
structure Message where
  /-- Published method name, independent of any HTTP route. -/
  method : String
  /-- Required for commands and point reads. -/
  id? : Option String := none
  /-- Optimistic pin checked before invoking the operation. -/
  revision? : Option String := none
  /-- A present null is an input and must reach validation. -/
  body? : Option Payload := none
  deriving ToJson

-- Option Json normally collapses null and omission. Only omission is bodyless.
instance : FromJson Message := ⟨fun j => do
  let fields ← j.getObj?
  unless fields.toList.all (fun (k, _) => ["method", "id", "revision", "body"].contains k) do
    throw "unknown invocation field"
  let text := fun key => (fields.get? key).mapM (fun v => v.getStr?)
  return ⟨← j.getObjValAs? _ "method", ← text "id", ← text "revision", fields.get? "body"⟩⟩

/-- One response per input line. The revision belongs to the same lease as the body. -/
structure LineReply (Body : Type) where
  /-- Endpoint-specific success or public error projection. -/
  body : Body
  /-- Actual application digest. -/
  revision : String
  /-- Transport result, including malformed input or stale revision. -/
  status : Nat
  deriving ToJson, FromJson

/-- Newly allocated identity in the active partition. -/
structure Created where
  /-- Key to use on subsequent operations. -/
  id : String
  deriving ToJson, FromJson

/-- Standard transition projection for commands without a snapshot response. -/
structure CommandResult where
  /-- Whether the candidate replaced the stored row. -/
  applied : Bool
  /-- Declared external outcome token. -/
  outcome : String
  deriving ToJson, FromJson

/-- A rejected command that would otherwise project a row. -/
structure Rejection where
  /-- Declared external rejection token. -/
  code : String
  deriving ToJson, FromJson

/-- Workflow completion distinguishes an authored failure from transport failure. -/
structure WorkflowResult where
  /-- Terminal outcome token. -/
  outcome : String
  /-- Only emitted for failed terminals. -/
  failed? : Option Bool := none
  deriving ToJson, FromJson

/-- Successful browser validation, including applied defaults. -/
structure Validated (Command : Type) where
  /-- Normalized command. -/
  value : Command
  deriving ToJson, FromJson

/-- ABI v1 preview is a positional pair. It never commits the candidate. -/
structure Preview where
  /-- Caller-owned snapshot. -/
  before : Object
  /-- Raw command, validated after the snapshot. -/
  command : Payload

instance : ToJson Preview := ⟨fun p => toJson (p.before, p.command)⟩
instance : FromJson Preview := ⟨fun j => do
  let (x, y) ← fromJson? j
  return ⟨x, y⟩⟩

/-- One staged event. The artifact pins its payload layout and enum dependencies.
This value carries no delivery metadata. -/
structure NamedEvent (Text Body : Type) where
  /-- Stable event identity, independent of the transition. -/
  «type» : Text
  /-- Exact contract revision. -/
  revision : Nat
  /-- Evaluated fields of this contract. -/
  payload : Body
  deriving Lean.ToJson

/-- Reference resolved against the resulting row. Rust can borrow the strings. -/
structure Address (Text : Type) where
  /-- Target entity identity. -/
  entity : Text
  /-- Exact target revision. -/
  revision : Nat
  /-- Partition of the resulting row. -/
  partition : Text
  /-- Referenced entity key. -/
  id : Text
  deriving ToJson, FromJson

/-- Full transition projection. The host can serialize borrowed fields,
events and references before committing, without copying the candidate. -/
structure Decision (Row Events Links Token : Type) where
  /-- Whether the transition was accepted. -/
  applied : Bool
  /-- Candidate on acceptance, original snapshot on rejection. -/
  after : Row
  /-- Ordered events, empty on rejection. -/
  emissions : Events
  /-- External outcome value. -/
  outcome : Token
  /-- Omitted for external roots. A declared root can have zero links. -/
  references? : Option Links
  deriving ToJson, FromJson

/-- Net difference from an immutable resident snapshot. Applying changes to
the original row recovers the full Decision, including on rejection. -/
structure Delta (Changes Events Links Token : Type) where
  /-- Whether the transition was accepted. -/
  applied : Bool
  /-- Only fields whose final value differs. Empty on rejection. -/
  changes : Changes
  /-- Same ordered events as the full decision. -/
  emissions : Events
  /-- External outcome value. -/
  outcome : Token
  /-- Omitted only for external roots. -/
  references? : Option Links
  deriving ToJson, FromJson

/-- Internal resident binary protocol, independent of artifact revisions. -/
def previewVersion : Nat := 1

/-- Positional encodings for a single admitted preview plan. -/
inductive SlotKind where
  /-- Exact JavaScript safe integer in a little-endian binary64. -/
  | integer
  /-- Single byte, zero or one. -/
  | flag
  /-- UTF-8 with a little-endian 32-bit byte count. -/
  | text
  /-- Little-endian 16-bit index into the external token list. -/
  | cases : List String → SlotKind
  deriving ToJson, FromJson

/-- A private layout bound to the loaded artifact by the codec handshake.
Slot order is local to this instance and never enters persisted identity. -/
structure PreviewLayout where
  /-- Binary protocol version checked before the first request. -/
  version : Nat
  /-- All command fields in positional order. -/
  command : List (String × SlotKind)
  /-- Full state schema indexed by changed field number. -/
  state : List (String × SlotKind)
  /-- Record fields in order, or null for text emissions. -/
  event : Option (List (String × SlotKind))
  /-- External tokens indexed by decision ordinal. -/
  outcomes : List String
  /-- Null omits references, false means an empty map, true adds a JSON tail. -/
  references : Option Bool
  deriving ToJson, FromJson

/-- Snapshot execution takes both named arguments and caller-owned source bags. -/
structure Snapshot (Args Sources : Type) where
  /-- Named arguments, excluding trusted partition scope. -/
  args : Args
  /-- Ordered occurrences by source identity. -/
  rows : Sources
  deriving ToJson, FromJson

/-- Live query callers cannot supply source rows. -/
structure QueryRequest where
  /-- Named arguments for the admitted statement. -/
  args : Object
  deriving ToJson, FromJson

/-- Forward navigation over one fresh observation. A missing endpoint
cursor is explicit JSON null. Tokens stay opaque to clients. -/
structure PageInfo where
  /-- Another matching row existed in this observation. -/
  hasNextPage : Bool
  /-- Applied page size, including for a short final page. -/
  limit : Nat
  /-- Position of the first emitted row, if present. -/
  startCursor : Option String
  /-- Position to use for the next request, if present. -/
  endCursor : Option String
  deriving ToJson, FromJson

/-- Cursor GET response. The declaration determines the item schema. -/
structure CursorPage (Item : Type) where
  /-- Matching rows in the declared order. -/
  items : List Item
  /-- Continuations for this result. -/
  pageInfo : PageInfo
  deriving ToJson, FromJson

-- The catalog owns the closed set of semantic errors. Their JSON operands
-- are positional, including the observed cardinality.
deriving instance ToJson, FromJson for Cohesive.Catalog.QueryError

/-- A query failure is either semantic or an exact work-limit observation. -/
inductive QueryFailure where
  /-- A database probe observed more than this many inputs. -/
  | workLimit : Nat → QueryFailure
  /-- A failure of the logical query. -/
  | semantic : Cohesive.Catalog.QueryError → QueryFailure

instance : ToJson QueryFailure := ⟨fun
  | .semantic e => toJson e
  | .workLimit limit => Json.mkObj [("workLimit", toJson limit)]⟩
instance : FromJson QueryFailure := ⟨fun j => do
  unless (← j.getObj?).size == 1 do throw "expected one query failure"
  if let .ok n := j.getObjVal? "workLimit" then return .workLimit (← fromJson? n)
  return .semantic (← fromJson? j)⟩

/-- One complete ordered bag or one failure. Never a prefix. -/
inductive QueryResult (Row : Type) where
  /-- Zero or more rows in encounter order. -/
  | rows : List Row → QueryResult Row
  /-- Domain or work-limit failure. -/
  | error : QueryFailure → QueryResult Row
  deriving ToJson, FromJson

/-- Counters for the bounded mixed fixture transport. -/
structure Observed where
  /-- Transferred occurrences. -/
  rows : Nat
  /-- Transferred payload bytes. -/
  bytes : Nat
  /-- Unique lookup keys. -/
  distinctKeys : Nat
  /-- Calls including the driver. -/
  roundTrips : Nat
  /-- Maximum matches per key. -/
  fanOut : Nat
  /-- Joined occurrences. -/
  outputRows : Nat
  /-- Charged evaluator steps. -/
  work : Nat
  deriving ToJson, FromJson

/-- Simulation identifies the approved recipe separately from its observations. -/
structure Simulation (Row : Type) where
  /-- Physical plan fingerprint. -/
  physical : String
  /-- Fixture transfer counters. -/
  fixture : Observed
  /-- Complete outcome of the local evaluation. -/
  result : QueryResult Row
  deriving ToJson, FromJson

end Cohesive.Portable.Wire.Runtime
