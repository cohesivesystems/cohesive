import Cohesive.Portable.Application
import Cohesive.Portable.QueryIR
import Cohesive.Portable.TransitionIR

/-!
# Offline application composition

An application owns typed declarations and explicit public bindings. Several
protocols may expose the same operation. The only dispatch identity is the
exact operation reference. A route or method never becomes a workflow target.
-/
namespace Cohesive.Portable.IR.Application

/-- Every mapped response in the current adapter profile carries a body. -/
def Status.supported (code : Nat) : Bool :=
  200 ≤ code && code < 600 && ![204, 205, 304].contains code

/-- An exhaustive command mapping uses semantic outcome IDs in declaration
order. Every admitted response carries a body under the current profile. -/
structure Status where
  /-- Case ID or distinct legacy text outcome. -/
  outcome : String
  /-- HTTP response status. -/
  code : Nat
  /-- Informational and bodyless responses cannot carry the result. -/
  valid : Status.supported code = true := by decide
  deriving DecidableEq

/-- A fixed value is the complete canonical command object, checked against
the linked transition before publication and again at reader admission. -/
inductive RequestBody where
  /-- Decode and validate the command from the HTTP body. -/
  | json
  /-- Use the linked constant and require an empty body. -/
  | fixed : Lean.Json → RequestBody
  deriving BEq, Lean.ToJson

/-- Which command result the HTTP adapter discloses. -/
inductive Reply where
  /-- Return the ordinary command response in application scope. -/
  | standard
  /-- Expose the full decision. A declared entity takes its partition from the path. -/
  | decision
  /-- Return a point projection of the same root on success. -/
  | projected (query : Ref)
  /-- Return the projected commit or the declared failure representation. -/
  | action (query : Ref) (input : RequestBody) (errors : ErrorBody)
  deriving BEq

/-- Only commands have a case mapping and a configurable result projection. -/
structure HttpCommand where
  /-- Response projection independent of the operation body. -/
  reply : Reply
  /-- Exactly one entry per outcome, including unreachable enum cases. -/
  statuses : List Status
  deriving BEq

/-- A resolved operation tagged by its catalog kind. The protocol supplies
only its command-specific options. JSON Lines needs no HTTP response table. -/
inductive Operation (options : Type) where
  /-- Read one row by local identity. -/
  | read (target : Ref)
  /-- Execute a parameterized relational query. -/
  | catalog (target : Ref)
  /-- Create an absent subject. -/
  | create (target : Ref)
  /-- Execute one transition. -/
  | command (target : Ref) (response : options)
  /-- Invoke a named process. -/
  | workflow (target : Ref)
  deriving BEq

/-- Address of the declaration, independent of the protocol name. -/
def Operation.target : Operation options → Ref
  | .read t | .catalog t | .create t | .command t _ | .workflow t => t

/-- An HTTP binding after target resolution and route checks. -/
structure Http where
  /-- Unique within the HTTP surface, independent of JSON Lines names. -/
  name : String
  /-- Validated path template including any key selectors. -/
  segments : List Segment
  /-- Exact target and response policy. -/
  operation : Operation HttpCommand
  deriving BEq

/-- Render the original template from its validated segments. -/
def Http.path (route : Http) : String :=
  String.intercalate "/" (route.segments.map fun
    | .id => "{id}"
    | .partition => "{partition}"
    | .literal text => text)

/-- Derive the verb from the operation once for validation and inspection. -/
def Http.method (route : Http) : Method :=
  match route.operation with
  | .read _ => .get
  | _ => .post

/-- Both endpoints share one exact target. The poll path supplies the link
in every receipt. Admission lifetime follows the workflow and deployment. -/
structure AdmissionPolicy where
  /-- Request identity field outside the workflow argument record. -/
  identity : String
  /-- Public name of the read-only client method. -/
  pollName : String
  /-- Validated GET template with one operation ID capture. -/
  pollPath : String
  /-- Ordered workflow wire tokens and their public status, or null for failure. -/
  results : List (String × Option String)
  deriving BEq, Lean.ToJson

/-- Single-root GET. A null parent selects the bare collection. -/
structure ViewPolicy where
  /-- Total path to the source collection. -/
  collection : List String
  /-- Item text field for stable UTF-16 ordinal ordering. -/
  orderBy : List String
  /-- Public item labels and typed selections. -/
  columns : List (String × Selector)
  /-- Collection output name and root fields for a nested response. -/
  parent : Option (String × List (String × Selector))
  /-- Inclusive total number of projected collection items. -/
  maxRows : Nat
  /-- Inclusive byte limit after web JSON escaping. -/
  maxBytes : Nat
  /-- Numeric priority ahead of the ordinal tie breaker. -/
  descending? : Option (List String) := none
  /-- Semantic prefix length, independent of the response budget. -/
  take? : Option Nat := none
  deriving BEq, Lean.ToJson

/-- Linked selectors for two presentations of a single relational result. -/
structure GroupPolicy where
  /-- Public name. -/
  name : String
  /-- List path containing one invocation argument. -/
  path : String
  /-- Group identifier. -/
  key : List String
  /-- Leading descending order. -/
  descending : List String
  /-- List inclusion. -/
  visible : List String
  /-- Invariant group fields. -/
  header : List (String × Selector)
  /-- Child array name. -/
  collection : String
  /-- Child identifier. -/
  orderBy : List String
  /-- Child fields. -/
  columns : List (String × Selector)
  /-- Visible group limit. -/
  take : Nat
  /-- Acquisition budget. -/
  maxRows : Nat
  /-- Response budget. -/
  maxBytes : Nat
  deriving BEq, Lean.ToJson

instance : BEq Query.Document where
  beq x y := x.target == y.target && x.source == y.source && x.definition == y.definition

/-- The protocol boundary. Private operations have no entry here. -/
inductive Endpoint where
  /-- Independent read with two result presentations. -/
  | grouped (policy : GroupPolicy) (query : Query.Document)
  /-- Paired read and replacement on an external row. -/
  | correction (binding : Correction)
  /-- A point GET with an exact stored-result requirement. -/
  | materialized (name path : String) (view : Materialization)
  /-- An ordered occurrence collection linked at deployment. -/
  | streamGet (name path : String) (view : Storage.StreamView)
  /-- Named route, including command response policy when applicable. -/
  | http (route : Http)
  /-- A read-only projection of an exact catalog query. -/
  | view (name path : String) (target : Ref) (policy : ViewPolicy)
  /-- Execute by path key and return the projection from the same transaction. -/
  | transaction (name : String) (method : Method) (path : String) (target : Ref)
      (statuses : List Status) (query : Ref)
  /-- Paired admission and polling cannot address different workflows. -/
  | admission (name path : String) (target : Ref) (policy : AdmissionPolicy)
  /-- Named request on the line-oriented transport. -/
  | jsonLines (method : String) (operation : Operation Unit)
  deriving BEq

/-- Exact operation exposed by this endpoint. -/
def Endpoint.target : Endpoint → Ref
  | .grouped _ q => q.target
  | .correction c => c.subject
  | .streamGet _ _ m => m.target
  | .materialized _ _ m => m.projection.target
  | .http route => route.operation.target
  | .transaction _ _ _ target _ _ => target
  | .view _ _ target _ | .admission _ _ target _ => target
  | .jsonLines _ op => op.target

/-- One service invocation. The application catalog owns the target's
kind, input and native result. Extra result authorities are explicit. -/
inductive ServiceCall where
  /-- Return the target's native contract. -/
  | invoke : Ref → ServiceCall
  /-- Disclose a transition decision. -/
  | decision : Ref → ServiceCall
  /-- Observe an exact projection of the transition commit. -/
  | action : Ref → Ref → ServiceCall
  /-- Run the result query inside the workflow attempt. -/
  | transaction : Ref → Ref → ServiceCall
  /-- Project a relational result through a presentation. -/
  | view : Ref → ServiceCall
  /-- Start a workflow with independent observation of its status. -/
  | admit : Ref → ServiceCall
  deriving BEq, Ord, Lean.ToJson

/-- Canonically ordered, exact operation dependencies, independent of routes. -/
structure ServiceDefinition where
  /-- Stable service identity and revision. -/
  target : Ref
  /-- Unique local names and unambiguous invocation contracts. -/
  operations : List (String × ServiceCall)
  deriving BEq, Lean.ToJson

/-- Recover the service contract from a checked binding. Paths, response
codes, input encodings and client method names do not contribute. -/
def Endpoint.serviceCall : Endpoint → Option ServiceCall
  | .jsonLines _ op => some (.invoke op.target)
  | .http h => some <| match h.operation with
    | .command t opts => match opts.reply with
      | .standard => .invoke t
      | .decision => .decision t
      | .projected q | .action q .. => .action t q
    | op => .invoke op.target
  | .transaction _ _ _ t _ q => some (.transaction t q)
  | .view _ _ t _ => some (.view t)
  | .admission _ _ t _ => some (.admit t)
  | .materialized .. | .streamGet .. | .grouped .. | .correction .. => none

/-- A receipt-backed operation must fence publication against this condition.
An absent subject is evaluated from the exact linked initializer. -/
inductive SubjectCondition where
  /-- The row must still be at the version observed for this decision. -/
  | present
  /-- The identity must still be vacant at publication. -/
  | absent : Ref → SubjectCondition
  deriving Lean.ToJson

/-- A command plus the dependencies and obligations of its owning module.
These facts determine admission, without asserting that a proof was run. -/
structure LinkedCommand where
  /-- Exact command identity, definition and diagnostic location. -/
  document : Transition.Document
  /-- Enum closure of the root, references, invariant and this command. -/
  enums : Std.TreeMap String EnumSchema
  /-- Whether evaluation needs checked signed arithmetic and overflow evidence. -/
  requiresArithmetic : Bool
  /-- Ordinary repositories retain the original present-row execution path. -/
  subject : Option SubjectCondition

/-- Commands share the root, seed rows, references, reads and initializers. -/
structure Module where
  /-- Checked observation contracts and entity-owned operations. -/
  state : EntityDefinition
  /-- Every declared command, including internal workflow steps. -/
  transitions : Array LinkedCommand
  /-- Root-specific command concurrency retained independently of placement. -/
  concurrency : Concurrency

/-- Complete offline application in declaration order. No authoring
closures, live adapters, solver assertions or encoded documents are retained. -/
structure Definition where
  /-- Stable application identity and exact revision. -/
  target : Ref
  /-- Trusted scope for ordinary operations. -/
  partition : String
  /-- Minimum per-commit repository requirement. -/
  repository : Repository
  /-- State owners and command declarations. -/
  entities : Array Module
  /-- Relational queries with their own source catalogs. -/
  queries : Array Query.Document
  /-- Process definitions and exact operation dependencies. -/
  workflows : Array Process.Document
  /-- Public protocol bindings in authoring order. -/
  endpoints : Array Endpoint
  /-- Optional explicit interface for application operations. -/
  service? : Option ServiceDefinition := none

private def validStreamRef (ref : Ref) : Bool :=
  !ref.id.isEmpty && !ref.id.contains '\x00' && 0 < ref.revision && ref.revision < 2^53

/-- Check a stream against the exact published contract, including its
payload schema and optional producer. An update can come from an external
table, so only deployment can establish availability of that source. -/
def Definition.checkStream (app : Definition) (source : Storage.Stream) : Except String Unit := do
  unless validStreamRef source.target do throw s!"invalid stream '{source.target.id}'"
  match source with
  | .changes c => throw s!"{c.target.id}: complete changes require a maintenance subscription"
  | .published event producer =>
    unless app.entities.any (fun group => group.transitions.any fun t =>
        let doc := t.document
        producer.all (· == doc.target) && match doc.definition.outputs with
          | .closed (.named specs) _ => specs.contains event
          | _ => false) do
      throw s!"{event.id}: no matching named event contract and producer"
  | .updates stream =>
    let labels := "id" :: stream.columns.map (·.label)
    unless validStreamRef stream.subject && !stream.columns.isEmpty && labels.all Get.validPartition &&
        labels.eraseDups == labels do
      throw s!"{stream.target.id}: expected a versioned source and distinct projection labels excluding id"

/-- Check the independent consumer identity in addition to its source. -/
def Definition.checkSubscription (app : Definition) (view : Storage.StreamView) : Except String Unit := do
  let ref := view.target
  unless validStreamRef ref do
    throw s!"invalid subscription '{ref.id}'"
  app.checkStream view.stream

end Cohesive.Portable.IR.Application
