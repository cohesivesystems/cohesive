import Cohesive.Portable.IR
import Cohesive.Storage.Streams
import Cohesive.Portable.Navigation
import Cohesive.Portable.RuntimeWire
import Cohesive.Portable.WorkflowIR
import Cohesive.Relations.Plan
import Cohesive.Model.Json
import Cohesive.Transitions.Transition

namespace Cohesive.Portable
open Lean (Json toJson)

/-- Single-key isolation. A rejection leaves the stored record unchanged.
An applied decision publishes the entire candidate before returning ordered emissions.
Durability additionally requires recovery of the decision across host failure. -/
inductive Repository where
  /-- Apply or reject one entity change in isolation. A restart may lose the row. -/
  | atomicEntity
  /-- Require recovery across restart. The in-memory host rejects this requirement. -/
  | durableAtomicEntity
  /-- Commit state and an immutable operation receipt together, for this host lifetime. -/
  | atomicReceipts
  /-- Retain both state and operation receipts across host restarts. -/
  | durableReceipts
  deriving Lean.ToJson

/-- Receipt profiles require an explicit subject condition on every command. -/
def Repository.receipts : Repository → Bool
  | .atomicReceipts | .durableReceipts => true
  | .atomicEntity | .durableAtomicEntity => false

/-- One HTTP code per case in declaration order. A change in case IDs or order invalidates stale tables. -/
structure ClosedResponses (e : EnumSchema) where
  /-- Case and HTTP status pairs for both applied and rejected outcomes. -/
  entries : List (Case e × Nat)
  /-- The case IDs must match the schema exactly once each, in declaration order. -/
  exhaustive : entries.map (·.1.id) = e.cases.map Prod.fst

/-- Text outcomes use the distinct literals in guard and return order. -/
abbrev Responses : Contract → Type
  | .scalar .text => List (String × Nat)
  | .scalar (.enumeration e) => ClosedResponses e
  | _ => Empty

/-- Either the repository supplies the key or the declared entity owns it. -/
inductive Binding (s : Schema) where
  /-- Supply keys separately from the state record, as in the Driver example. -/
  | external (id : String)
  /-- Derive keys from the root row and use references to project related keys. -/
  | declared (root : Entity s) (references : List (Reference root) := [])

instance : Coe (Entity s) (Binding s) := ⟨fun root => .declared root⟩

/-- Infer the module schema from a binding, including externally keyed roots. -/
abbrev Binding.schema {s : Schema} (_ : Binding s) := s

/-- A command names the root. Its module owns the reference list. -/
abbrev Binding.owner : Binding s → Binding s
  | .external name => .external name
  | .declared root _ => .declared root

/-- A point read requires identity and partition selectors in the row. -/
abbrev Binding.Query : Binding s → Type
  | .external _ => Empty
  | .declared root _ => IR.PointRead root

/-- Only a declared entity can initialize its own identity field. -/
abbrev Binding.Create : Binding s → Type
  | .external _ => Empty
  | .declared root _ => IR.Create root

/-- Entity definition ID used to select the root. Individual rows have their own IDs. -/
def Binding.id : Binding s → String
  | .external name => name
  | .declared e _ => e.id

/-- External bindings need a separate key. Declared entities carry both selectors in each row. -/
abbrev Binding.Seed : Binding s → Type
  | .external _ => String × Record s.shape
  | .declared .. => Record s.shape

/-- Pair a seed with its local ID for export. The partition stays in the declared row. -/
def Binding.seed : (b : Binding s) → b.Seed → String × Record s.shape
  | .external _, pair => pair
  | .declared e _, row => ((e.key row).id, row)

private def keyChar (c : Char) : Bool :=
  c.isAlphanum || c == '_' || c == '-'

/-- A fixed local scope must be addressable by the portable entity adapter. -/
def Get.validPartition (partition : String) : Bool :=
  !partition.isEmpty && partition.toList.all keyChar

/-- A path variable occupies an entire segment. Literal text containing
braces never becomes part of the key or partition by substitution. -/
inductive IR.Application.Segment where
  /-- Literal route text, including the empty prefix before a leading slash. -/
  | literal (value : String)
  /-- A row ID within its partition. -/
  | id
  /-- A partition supplied by an explicit full-decision route. -/
  | partition
  deriving BEq, Repr

namespace IR.Application.Segment

/-- Preserve all segment boundaries, including trailing slashes. -/
def parse (path : String) : List Segment :=
  (path.toList.splitOnP (· == '/')).map fun part =>
    if part == "{id}".toList then .id
    else if part == "{partition}".toList then .partition
    else .literal (String.ofList part)

/-- Check a keyed path against the native route grammar. -/
def validKey (parts : List Segment) (partitioned : Bool) : Bool :=
  parts.head? == some (.literal "") && parts.count .id == 1 &&
    (if partitioned then parts.count .partition == 1 && parts.idxOf .partition < parts.idxOf .id
      else !parts.contains .partition) &&
    parts.all fun
      | .literal value => value != "." && value != ".." && value.toList.all fun c => keyChar c || c == '.'
      | _ => true

end IR.Application.Segment

/-- Match the native local route grammar with exactly one ID segment. -/
def Get.validPath (path : String) : Bool :=
  IR.Application.Segment.validKey (IR.Application.Segment.parse path) false

/-- A local HTTP binding supplies the partition. Only the ID comes from the URL. -/
structure Get (root : Entity s) where
  /-- The root determines the input schema and the projection determines the response. -/
  query : IR.PointRead root
  /-- Fixed local scope supplied by the application. This alone provides no authorization. -/
  partition : String
  /-- GET path with one `{id}` segment. Clients cannot supply a partition placeholder. -/
  path : String
  /-- Check the same nonempty ASCII key alphabet used by the native adapter. -/
  partitionValid : Get.validPartition partition = true := by decide
  /-- Reject malformed templates, including dot segments, at declaration time. -/
  pathValid : Get.validPath path = true := by decide

/-- Resolve the trusted partition from the binding and accept only a local ID. -/
def Get.eval {root : Entity s} (binding : Get root) (rows : List (Record s.shape))
    (id : String) : Option (Record binding.query.result) :=
  binding.query.eval rows ⟨binding.partition, id⟩

/-- A transition with the state, seeds and guarantees required for verification.
The linker assembles it from a command and the owning entity module. -/
structure TransitionModel (s c : Schema) (event : Events) (outcome : Contract) where
  /-- Select the root schema and how the host locates one mutable row. -/
  entity : Binding s
  /-- Logical name of the transition, independent of the POST route. -/
  operation : String
  /-- Location for diagnostics. `location%` records the filename, line and column. -/
  source : String
  /-- Apply ordered guards and compute a candidate, emissions and an outcome. -/
  action : Transition s.shape c.shape event outcome
  /-- State predicate required of seeds and candidates. The empty right binding excludes commands. -/
  invariant : Expr s.shape .nil flag
  /-- Minimum isolation and recovery guarantees required from the selected adapter. -/
  repository : Repository
  /-- Initial rows for a fresh host. Publishing a compatible revision retains the current rows. -/
  seeds : List entity.Seed
  /-- Defaults and command rules applied before the transition. Schema refinements also apply. -/
  input : InputContract c := {}

/-- A concrete observation must satisfy all refinements and the entity invariant. -/
def safeObservation (s : Schema) (inv : Expr s.shape .nil flag) (row : Record s.shape) : Bool :=
  inv.eval row () && (({} : InputContract s).violations row).isEmpty

/-- Both schema refinements and the application invariant must hold. -/
def TransitionModel.safe (app : TransitionModel s c e o) (x : Record s.shape) : Bool :=
  safeObservation s app.invariant x

/-- Search the finite tree of commands from a seed. Return the shortest prefix on
the first failing path. Rejected commands leave the snapshot unchanged, so their
suffixes are already covered by the remaining search at this node. -/
def TransitionModel.counterexample (app : TransitionModel s c e o) (commands : List (Record c.shape)) :
    Nat → Record s.shape → Option (List (Record c.shape))
  | 0, x => if app.safe x then none else some []
  | depth + 1, x =>
    if !app.safe x then some []
    else commands.findSome? fun cmd =>
      if !(app.input.violations cmd).isEmpty then none else
      match app.action.decide x cmd with
      | .error _ => none
      | .ok a => (app.counterexample commands depth a.after).map (cmd :: ·)

private def encodeEmission : (e : Events) → e.Value → Json
  | .plain k, v => encodeValue k v
  | .named _, v => toJson (Wire.Runtime.NamedEvent.mk v.contract.id v.contract.revision
      (encode v.contract.fields v.payload))

/-- Produce a differential test case for a typed snapshot and normalized command.
This runs the transition directly. The caller supplies valid inputs. Rejection retains
the original row and produces no events. Reference keys describe the resulting row. -/
def TransitionModel.fixture (app : TransitionModel s c e o) (x : Record s.shape) (y : Record c.shape) : Json :=
  let result := match app.action.decide x y with
    | .error r => (false, x, [], r)
    | .ok a => (true, a.after, a.emissions, a.outcome)
  let links : Option (Std.TreeMap String (Wire.Runtime.Address String)) :=
    match app.entity with
    | .external _ => none
    | .declared _ refs => some <| .ofList <| refs.map fun r =>
      let key := r.key result.2.1
      (r.field.directName.get r.valid.1, Wire.Runtime.Address.mk r.target.id r.target.revision key.partition key.id)
  let decision := Wire.Runtime.Decision.mk result.1 (encode s.shape result.2.1)
    (result.2.2.1.map (encodeEmission e)) (encodeValue o result.2.2.2) links
  (toJson decision).mergeObj (Json.mkObj [("before", encode s.shape x), ("command", encode c.shape y)])

/-- A named transition with the state owner and command, event and outcome
contracts required to resolve references before execution. -/
structure Command (root : Binding s) (command : Schema) (event : Events := .plain text) (outcome : Contract := text) where
  /-- Unique application-wide symbol, independent of any route. -/
  id : String
  /-- Exact revision used by endpoint and workflow references. -/
  revision : Nat
  /-- Location of the authoring declaration for diagnostics. -/
  source : String
  /-- Guards and writes observe the original row and normalized command. -/
  action : Cohesive.Transition s.shape command.shape event outcome
  /-- Defaults and predicates evaluated before the first guard. -/
  input : InputContract command := {}
  /-- None requires a present row. A creation command evaluates on this root's
  template and may publish only while the addressed identity is absent. -/
  createIfAbsent : Option root.Create := none

/-- Declare an insert-only transition. Its initializer must also be declared
by the owning module. Rejection never persists the candidate. -/
def createIfAbsent {root : Entity s} (initial : IR.Create root)
    (op : Command (.declared root) cmd event result) :
    Command (.declared root) cmd event result :=
  { op with createIfAbsent := some initial }

/-- One logical responder must settle with a success or a declared failure.
The deployment supplies routing, never the payload or response definitions. -/
structure RequestContract where
  /-- Stable interaction identity. -/
  id : String
  /-- Exact contract revision. -/
  revision : Nat
  /-- Outbound payload. -/
  input : Shape
  /-- Successful reply fields. -/
  output : Shape
  /-- Domain failure fields. Transport failures do not synthesize these. -/
  errors : Shape
  /-- Same identity bounds as other portable definitions. -/
  valid : id ≠ "" ∧ 0 < revision ∧ revision < 2^53 := by decide

/-- A statically selected same-entity transition. Its input is built from
the captured original command and the validated reply, never a caller-selected target. -/
structure ResponseRoute (root : Entity s) (capture response : Shape) where
  /-- Command schema including refinements. -/
  command : Schema
  /-- Closed domain outcome of this continuation. -/
  result : EnumSchema
  /-- Events the continuation can publish. -/
  publishes : Events
  /-- Exact local handler. -/
  handler : Command (.declared root) command publishes (enumeration result)
  /-- Closed expression over the two immutable bindings. -/
  arguments : Expr capture response (object command.shape)

/-- Which entity version the receiving transition may observe. -/
inductive Settlement where
  /-- The original guard and the continuation share one version. No earlier commit. -/
  | inlineReply
  /-- Commit before dispatch. The handler sees the latest committed row. -/
  | deferred
  deriving Lean.ToJson, BEq

/-- One request boundary with two exhaustive continuations. This deliberately
cannot be passed to a command-only host that would silently drop the request. -/
structure Interaction (root : Entity s) (cmd : Schema) (result : EnumSchema)
    (publishes : Events) (contract : RequestContract) where
  /-- Guard-only admission for inline execution, or the initiating commit. -/
  start : Command (.declared root) cmd publishes (enumeration result)
  /-- Evaluate on the original state and normalized command. -/
  payload : Expr s.shape cmd.shape (object contract.input)
  /-- Controls the publication boundary, independently of elapsed time. -/
  settlement : Settlement
  /-- Selected only by a validated success. -/
  success : ResponseRoute root cmd.shape contract.output
  /-- Selected only by a validated failure. -/
  failure : ResponseRoute root cmd.shape contract.errors

/-- A plain transition can publish any number of declared events. The bounded
request profile admits one request site with a mandatory reply channel. -/
abbrev Transition (root : Entity s) (command : Schema) (outcome : EnumSchema)
    (publishes : Events := .named []) (requests : List RequestContract := []) : Type :=
  match requests with
  | [] => Command (.declared root) command publishes (enumeration outcome)
  | [r] => Interaction root command outcome publishes r
  | _ => Empty

/-- A selector for one symbolic row in a two-input expression. The source
shape determines the available paths, even if the two rows share labels. -/
abbrev Transition.Binding (row state payload : Shape) :=
  ⦃k : Contract⦄ → Path row k → Expr state payload k

/-- Supply lexical selectors for the snapshot and command at elaboration.
Only the materialized decision survives in the portable definition. -/
def Transition.define {root : Entity s} {cmd : Schema} {result : EnumSchema} {event : Events}
    (id : String) (revision : Nat) (source : String)
    (build : Binding s.shape s.shape cmd.shape → Binding cmd.shape s.shape cmd.shape →
      Cohesive.Transition s.shape cmd.shape event (enumeration result)) :
    Transition root cmd result event :=
  { id, revision, source, action := build (fun ⦃_⦄ p => .left p) (fun ⦃_⦄ p => .right p) }

/-- Keep each command's indices when collecting transitions on a single root. -/
inductive Command.Packed (root : Binding s) where
  /-- Carry the exact command contract through heterogeneous lists. -/
  | pack {cmd : Schema} {event : Events} {result : Contract} (definition : Command root cmd event result)

instance : CoeOut (Command root cmd event result) (Command.Packed root) := ⟨.pack⟩

/-- Concurrency policy for cooperating commands on one root, partition and key.
Neither case requires FIFO delivery or forbids detached computation after authority loss. -/
inductive Concurrency where
  /-- Competing evaluations may observe the same version and race to publish. -/
  | optimistic
  /-- Serialize live command transactions from authoritative read through publication. -/
  | serialized
  deriving BEq, Lean.ToJson

/-- Package a root and its typed operations without erasing their relationship.
All transitions see the same seeds, invariant and repository. -/
structure EntityModule where
  /-- Schema index of this module's root. -/
  schema : Schema
  /-- Row identity and references shared by all commands on this root. -/
  root : Binding schema
  /-- Invariant checked for every seed and transition. -/
  invariant : Expr schema.shape .nil flag
  /-- Initial rows used only when opening a fresh repository. -/
  seeds : List root.Seed := []
  /-- Independently addressable commands over the same rows. -/
  transitions : List (Command.Packed root.owner)
  /-- Named projections, including internal existence checks. -/
  queries : List root.Query := []
  /-- Optional server-generated identity initializers for this root. -/
  creates : List root.Create := []
  /-- Command concurrency policy for this root, including workflow steps. -/
  concurrency : Concurrency := .optimistic

/-- Materialize the same model for export, bounded checks and reference fixtures. -/
def EntityModule.model (group : EntityModule) (op : Command group.root.owner cmd event result)
    (repository : Repository) : TransitionModel group.schema cmd event result where
  entity := group.root
  operation := op.id
  source := op.source
  action := op.action
  input := op.input
  invariant := group.invariant
  seeds := group.seeds
  repository := repository

/-- A typed, versioned catalog operation. Deployment and trusted scope are
supplied independently. Both workflows and endpoints reference this value. -/
structure CatalogQuery (db : Catalog) (params result : Shape) where
  /-- Stable identity in the application operation namespace. -/
  id : String
  /-- Positive semantic revision. -/
  revision : Nat
  /-- Lean source location for admission diagnostics. -/
  source : String
  /-- The logical plan also used by the Lean reference interpreter. -/
  plan : Catalog.Plan db params result

/-- The local workflow profile accepts flat, non-enum scalar inputs.
Check the contract before linking, independently of document encoding. -/
def checkWorkflowInput : Shape → Except String Unit
  | .nil => pure ()
  | .field _ (.scalar (.enumeration _)) _ => throw "workflow enum input requires catalog support"
  | .field _ (.scalar _) tail => checkWorkflowInput tail
  | .field name _ _ => throw s!"{name}: workflow inputs require direct scalar fields"

/-- Register differently shaped queries without erasing their plans. -/
inductive CatalogQuery.Packed where
  /-- Preserve all three type indices until lowering. -/
  | pack {db : Catalog} {params result : Shape} (query : CatalogQuery db params result)

instance : CoeOut (CatalogQuery db params result) CatalogQuery.Packed := ⟨.pack⟩

/-- A read or command in a sequential or parallel branch. Keys are read
from the original request. Payload labels and types come from the operation. -/
inductive Workflow.Task (input : Shape) where
  /-- Supply named arguments from earlier continuation outputs. -/
  | forward {s : Schema} {root : Entity s} {cmd : Schema} {result : EnumSchema} {event : Events}
      (op : Transition root cmd result event) (key : Path input text)
      (args : IR.Process.Arguments)
  /-- Observe a point query without reserving the row. -/
  | read {s : Schema} {root : Entity s} (query : IR.PointRead root)
      (key : Path input text) (policy : Option IR.Process.ReadPolicy := none)
  /-- Test the top-level bag for nonemptiness. Evaluation errors abort the step. -/
  | someRows {db : Catalog} {params result : Shape} (query : CatalogQuery db params result)
      (args : Expr input .nil (object params))
  /-- Apply one transition with a named argument expression. -/
  | invoke {s : Schema} {root : Entity s} {cmd : Schema} {result : EnumSchema} {event : Events}
      (op : Transition root cmd result event) (key : Path input text)
      (command : Expr input .nil (object cmd.shape))

/-- A stable branch with sequential work. A missing row or rejected command
stops only this branch. Independent commits are never implicitly rolled back. -/
structure Workflow.Branch (input : Shape) where
  /-- Semantic identity, independent of declaration or completion order. -/
  id : String
  /-- At least one task. -/
  tasks : List (Workflow.Task input)
  /-- Optional resource budget to charge. -/
  capacity : Option String := none

/-- A lexical row scope preserves the immutable request as its tail. -/
abbrev Workflow.Focus (input row : Shape) := Shape.field "$row" (object row) input

/-- Structured control flow. Each fork owns exactly one reciprocal join.
External instructions resume through explicit labels in the same workflow. -/
inductive Workflow.Body : Shape → EnumSchema → Type where
  /-- Run the correction after a committed forward block if the remaining
  program aborts. A refused correction stops recovery with its own result. -/
  | saga (level : IR.Isolation) (body : Body input result) (undoLevel : IR.Isolation)
      (undo next : Body input result) : Body input result
  /-- Local transaction. Advancing commits before starting the continuation. -/
  | atomic (isolation : IR.Isolation) (body next : Body input result) : Body input result
  /-- Leave the transaction on a typed decline and run a terminal handler outside it. -/
  | rollback (reason : Case result) (handler : Body input result) : Body input result
  /-- Acquire the complete ordered bag once and retain it for the continuation. -/
  | fetch {db : Catalog} {params row : Shape} (name : String) (query : CatalogQuery db params row)
      (args : Expr input .nil (object params)) (next : Body input result) : Body input result
  /-- Check cardinality without evaluating a query or traversing its rows. -/
  | nonempty {db : Catalog} {params row : Shape} (name : String) (query : CatalogQuery db params row)
      (empty : Case result) (next : Body input result) : Body input result
  /-- Bind the only row for the remainder of the block. Both exceptions are explicit. -/
  | one {db : Catalog} {params row : Shape} (name : String) (query : CatalogQuery db params row)
      (empty multiple : Body input result) (next : Body (Workflow.Focus input row) result) : Body input result
  /-- Visit each occurrence under the declared policy. Empty results skip to the next step. -/
  | forEach {db : Catalog} {params row : Shape} (name : String) (query : CatalogQuery db params row)
      (policy : Workflow.Iteration (Path row text)) (action : Body (Workflow.Focus input row) result)
      (next : Body input result) : Body input result
  /-- Invoke one exact child per keyed occurrence. Keep its body
  for reference execution and link-time equivalence, then emit only the
  target, input projection and typed terminal mapping. -/
  | invokeProcess {params : Schema} {out : EnumSchema} (target : IR.Process.Ref)
      (entry : Body params.shape out) (labels : List String)
      (block : Fin labels.length → Body params.shape out)
      (args : Expr input .nil (object params.shape))
      (accepted : Case out) (rejected : Case result) (next : Body input result) : Body input result
  /-- Keep the local child definition for exact link checking. Only the
  owned instruction survives lowering. -/
  | ownedWork {params : Schema} {out : EnumSchema} (entry : Body params.shape out)
      (labels : List String) (block : Fin labels.length → Body params.shape out)
      (instruction : IR.Process.Effect) : Body input result
  /-- Keep each branch body at its own input and exit types until link time. -/
  | projectedWork {n : Nat} (job : Fin n → IR.Process.ProjectedJob)
      (params : Fin n → Schema) (out : Fin n → EnumSchema)
      (entry : (i : Fin n) → Body (params i).shape (out i))
      (labels : Fin n → List String)
      (block : (i : Fin n) → Fin (labels i).length → Body (params i).shape (out i))
      (mode : IR.Process.JoinMode) (ms : Nat)
      (ok : IR.Process.Outcome) (bad : IR.Process.Continuation) : Body input result
  /-- Link each compensation level to its exact request handler. -/
  | scopedWork {n : Nat} (group : Fin n → IR.Process.ReceiptGroup)
      (params : Fin n → Schema) (out : Fin n → EnumSchema)
      (entry : (i : Fin n) → Body (params i).shape (out i))
      (labels : Fin n → List String)
      (block : (i : Fin n) → Fin (labels i).length → Body (params i).shape (out i))
      (name : String) (ok refused review : IR.Process.Continuation)
      (withdraw : Option (IR.Process.Computation × IR.Process.Continuation)) : Body input result
  /-- Complete one iteration. Legal only in a row action. -/
  | advance : Body input result
  /-- Successful terminal outcome. -/
  | done (outcome : Case result) : Body input result
  /-- Authored failure is distinct from an adapter fault. -/
  | fail (outcome : Case result) : Body input result
  /-- Send through the admitting participant. The optional response
  carries its contract, sender, receiver, payload shape and fallback. -/
  | sendExchange (target sender receiver : IR.Ref) (fields : Shape)
      (args : IR.Process.Arguments) (next : IR.Process.Continuation)
      (reply : Option (IR.Ref × IR.Ref × IR.Ref × Shape × Case result)) : Body input result
  /-- Continue with the projected result of a successful task. -/
  | performInto (action : Workflow.Task input) (field : Option String)
      (name target : String) (missing : Case result) : Body input result
  /-- Continue on success, otherwise follow the explicit absence or rejection edge. -/
  | perform (task : Workflow.Task input) (yes no : Body input result) : Body input result
  /-- A typed condition on the incoming continuation environment. -/
  | boundChoice (test : IR.Expression IR.Process.BoundField .flag) (yes no : Body input result) : Body input result
  /-- A typed predicate over the immutable request. -/
  | choice (test : Expr input .nil flag) (yes no : Body input result) : Body input result
  /-- Exact text pattern with an explicit fallback. -/
  | matchText (key : Path input text) (pattern : String) (yes no : Body input result) : Body input result
  /-- Named branches, bounded dispatch and explicit threshold continuations. -/
  | parallel (branches : List (Workflow.Branch input)) (limits : IR.Process.WorkLimits)
      (join : IR.Process.JoinPolicy) (yes no : Body input result) : Body input result
  /-- A scheduler or adapter instruction with labeled outgoing edges. -/
  | effect (spec : IR.Process.Effect) : Body input result

/-- Half-open range in Lean source. Lines and Unicode character columns are one-based. -/
structure Workflow.Span where
  /-- File name without the machine-specific checkout path. -/
  file : String
  /-- First line of the statement. -/
  startLine : Nat
  /-- First column of the statement. -/
  startColumn : Nat
  /-- Line of the position immediately after the statement. -/
  endLine : Nat
  /-- Column immediately after the statement. -/
  endColumn : Nat
  deriving Lean.ToJson, BEq

instance : ToString Workflow.Span where
  toString s := s!"{s.file}:{s.startLine}:{s.startColumn}-{s.endLine}:{s.endColumn}"

/-- Authoring evidence alongside the inline body. Children follow the order of
the body operands in each constructor. No positions enter labels or portable IR. -/
inductive Workflow.SourceMap where
  /-- Generated nodes can have children without a source of their own. -/
  | node (span? : Option Workflow.Span) (children : List Workflow.SourceMap)

namespace Workflow.SourceMap

/-- Source-free leaf for programmatic bodies and implicit exits. -/
def empty : SourceMap := .node none []

/-- Statement associated with this body operand, when available. -/
def span? : SourceMap → Option Span
  | .node site _ => site

/-- Preserve a more specific inner statement when wrapping a script. -/
def locate (site : Span) : SourceMap → SourceMap
  | .node inner children => .node (inner <|> some site) children

/-- Follow a body operand. Synthetic steps such as retry timers inherit
the nearest authored statement. -/
def child (m : SourceMap) (index : Nat) : SourceMap :=
  let .node site children := m
  let sub := children[index]?.getD empty
  match site with
  | none => sub
  | some parent => sub.locate parent

end Workflow.SourceMap

/-- A workflow owns its public identity, request schema and result contract.
Paths index the underlying shape. Preflight checks the schema's field
refinements before any task. Plain shapes coerce to unconstrained schemas. -/
structure Workflow (input : Schema) (result : EnumSchema) where
  /-- Stable name in the common namespace of executable definitions. -/
  id : String
  /-- Positive semantic revision. -/
  revision : Nat
  /-- First activation. -/
  body : Workflow.Body input.shape result
  /-- Resumption bodies for external instructions and cancellation. -/
  continuations : List (String × Workflow.Body input.shape result) := []
  /-- When present, every operation participates in one transaction. -/
  atomicIsolation? : Option IR.Isolation := none
  /-- Retention and rediscovery of the public invocation across a host restart. -/
  durability : IR.Process.WorkflowDurability := .optional
  /-- Attempt policy on interruption, including caller-driven resumption. -/
  recovery : IR.Process.Recovery := .ephemeral
  /-- Optional cancellation cleanup process. -/
  finalizer : Option IR.Process.Child := none
  /-- Deadline for one request-backed finalizer, including retries. -/
  finalizerTimeoutMs? : Option Nat := none
  /-- Source location captured by the workflow syntax. -/
  source : String := ""
  /-- Inline statement ranges for compiler diagnostics only. -/
  sites : Workflow.SourceMap := .empty
  /-- Statement ranges for scheduled blocks, keyed by the same labels as continuations. -/
  continuationSites : Std.TreeMap String Workflow.SourceMap := {}

/-- Close owned work before requesting cleanup of this exact attempt.
The request contract carries the original input and cancellation context. -/
def Workflow.onCancellation (w : Workflow i r) (child : IR.Process.Child)
    (timeoutMs : Nat) : Workflow i r :=
  { w with finalizer := some child, finalizerTimeoutMs? := some timeoutMs }

/-- Require a single transaction per attempt. An ordinary return commits
and an authored failure rolls back, independently of the outcome token. -/
def Workflow.atomic (isolation : IR.Isolation) (w : Workflow input result) : Workflow input result :=
  { w with atomicIsolation? := some isolation }

private def Workflow.Body.isolationSites (sites : Workflow.SourceMap) :
    Body i r → List (IR.Isolation × Option Workflow.Span)
  | .saga level _ undoLevel _ next =>
    (level, sites.span?) :: (undoLevel, sites.span?) :: next.isolationSites (sites.child 2)
  | .atomic level body next =>
    (level, sites.span?) :: (body.isolationSites (sites.child 0) ++ next.isolationSites (sites.child 1))
  | .perform _ a b | .boundChoice _ a b | .choice _ a b | .matchText _ _ a b
  | .parallel _ _ _ a b | .forEach _ _ _ a b =>
    a.isolationSites (sites.child 0) ++ b.isolationSites (sites.child 1)
  | .rollback _ h | .fetch _ _ _ h | .nonempty _ _ _ h => h.isolationSites (sites.child 0)
  | .one _ _ empty many h =>
    empty.isolationSites (sites.child 0) ++ many.isolationSites (sites.child 1) ++ h.isolationSites (sites.child 2)
  | _ => []

/-- Transaction demands with their authored sites. Whole-attempt isolation
belongs to the declaration. A saga step owns both participant levels. -/
def Workflow.isolationSites (w : Workflow input result) : List (IR.Isolation × Option Workflow.Span) :=
  w.atomicIsolation?.toList.map (·, none) ++ w.body.isolationSites w.sites ++
    w.continuations.flatMap fun (label, b) => b.isolationSites (w.continuationSites.getD label .empty)

/-- Isolation demands of this invocation, including every possible branch. -/
def Workflow.isolations (w : Workflow input result) : List IR.Isolation :=
  w.isolationSites.map Prod.fst

/-- A saga has durable ownership of its confirmed effects. -/
def Workflow.Body.hasSaga : Body i r → Bool
  | .saga .. => true
  | .atomic _ a b | .perform _ a b | .boundChoice _ a b | .choice _ a b | .matchText _ _ a b =>
    a.hasSaga || b.hasSaga
  | .rollback _ h => h.hasSaga
  | _ => false

/-- First transaction rule violated in authored control-flow order. The path
names edges of the typed workflow body before lowering, not JSON offsets. -/
structure Workflow.ScopeDiagnostic where
  /-- Exact workflow declaration being checked. -/
  workflow : IR.Ref
  /-- Declaration site captured by the DSL, empty for unlocated definitions. -/
  source : String
  /-- Most specific authored statement, absent for declaration-wide rules. -/
  span? : Option Workflow.Span
  /-- Branch path from the declaration to the rejected operation or policy. -/
  path : List String
  /-- Stable process compilation code, independent of the rendered advice. -/
  code : String
  /-- Observed restriction and how to satisfy it. -/
  message : String
  deriving Lean.ToJson, BEq

instance : ToString Workflow.ScopeDiagnostic where
  toString d :=
    let location := (d.span?.map toString).getD d.source
    let site := if location.isEmpty then "" else location ++ " "
    s!"{site}{d.workflow.id}@{d.workflow.revision} /{String.intercalate "/" d.path} [{d.code}] {d.message}"

namespace Workflow

-- Keep paths in reverse order so sibling checks share the parent spine.
private def rejectScope (w : Workflow i r) (sites : SourceMap) (path : List String) (rule message : String) :
    Except ScopeDiagnostic Unit :=
  .error ⟨⟨w.id, w.revision⟩, w.source, sites.span?, path.reverse, "processes.compilation.atomicScope." ++ rule, message⟩

-- A registered participant must execute a command on every successful
-- path. A declined task must abort. An early return skips registration.
private def Body.checkParticipant (w : Workflow input result) (sites : SourceMap) (path : List String) (wrote : Bool) :
    Body i r → Except ScopeDiagnostic Unit
  | .advance => if wrote then pure () else
    rejectScope w sites path "missingCommand" "A saga participant must invoke a command before committing."
  | .perform (.read _ _ none) (.fail _) no => no.checkParticipant w (sites.child 1) ("absent" :: path) wrote
  | .perform task yes (.fail _) =>
    yes.checkParticipant w (sites.child 0) ("accepted" :: path) (wrote || (task matches .invoke ..))
  | .choice _ yes (.fail _) | .matchText _ _ yes (.fail _) =>
    yes.checkParticipant w (sites.child 0) ("then" :: path) wrote
  | .perform .. | .choice .. | .matchText .. =>
    rejectScope w sites ("decline" :: path) "participantDecline"
      "A saga participant must abort on refusal. Use 'else abort .outcome' instead of a normal return."
  | _ => rejectScope w sites path "participantStep"
      "Use a serial command-backed saga participant. Put the terminal return after the saga steps."

private def checkEffect (w : Workflow i r) (sites : SourceMap) (path : List String) (effect : IR.Process.Effect) :
    Except ScopeDiagnostic Unit :=
  let wait := fun step => rejectScope w sites (step :: path) "crossesDurableBoundary"
    s!"Atomic workflows cannot suspend at '{step}'. Move the suspension to a separate workflow."
  match effect with
  | .awaitMatch .. => wait "await"
  | .timer .. => wait "sleepUntil"
  | .durableCut .. => wait "checkpoint"
  | .repeatAcrossActivation .. => wait "repeat"
  | .request target .. | .exchange target .. | .emitEvent target .. | .sendSignal target ..
  | .reply target .. => rejectScope w sites ("effect" :: path) "containsExternalInteraction"
      s!"Interaction '{target.id}@{target.revision}' cannot run in a transaction. Move it to a separate workflow."
  | _ => rejectScope w sites ("effect" :: path) "scheduledStep"
      "A scheduled effect cannot run in a serial transaction. Move it to a separate workflow."

-- A whole attempt can capture rows up to the singleton selection. A lexical
-- block can advance or roll back. Neither may contain another transaction.
private def Body.checkSerial (w : Workflow input result) (sites : SourceMap) (path : List String)
    (inside capture : Bool) : Body i r → Except ScopeDiagnostic Unit
  | .done _ | .fail _ => pure ()
  | .advance => if inside then pure () else
    rejectScope w sites path "unexpectedAdvance" "End the workflow with return or abort outside an atomic block."
  | .saga _ body _ undo next => do
    if inside || w.atomicIsolation?.isSome then
      return ← rejectScope w sites ("saga" :: path) "nested" "A saga must own its transactions. Remove the enclosing transaction."
    body.checkParticipant w (sites.child 0) ("forward" :: "saga" :: path) false
    undo.checkParticipant w (sites.child 1) ("compensate" :: "saga" :: path) false
    match next with
    | .saga .. => next.checkSerial w (sites.child 2) ("next" :: path) false false
    | .done _ | .fail _ => pure ()
    | .atomic _ last (.done _) => last.checkParticipant w ((sites.child 2).child 0) ("final" :: path) false
    | _ => rejectScope w (sites.child 2) ("next" :: path) "sagaExit"
              "After a saga step use another step, a terminal result, or a final atomic participant followed by return."
  | .atomic _ body next => do
    if inside || w.atomicIsolation?.isSome then
      return ← rejectScope w sites ("atomic" :: path) "nested"
        "Transactions cannot nest. Use one whole-workflow transaction or sibling atomic blocks."
    body.checkSerial w (sites.child 0) ("atomic" :: path) true false
    next.checkSerial w (sites.child 1) ("next" :: path) false false
  | .rollback _ handler => if inside then handler.checkSerial w (sites.child 0) ("rollback" :: path) false false else
    rejectScope w sites ("rollback" :: path) "orphanRollback" "A rollback handler belongs to a lexical atomic block."
  | .perform (.read q _ (some _)) .. => rejectScope w sites ("read" :: path) "readPolicy"
      s!"Read '{q.id}' has an independent policy. Use an ordinary point read in a transaction."
  | .fetch _ q _ next | .nonempty _ q _ next =>
    if capture then next.checkSerial w (sites.child 0) ("next" :: path) inside true else
      rejectScope w sites ("rows" :: path) "capture"
        s!"Cannot capture or guard rows of '{q.id}' here. Fetch in Workflow.atomic before 'require one', or use 'require exists' to test existence."
  | .one _ q empty many next => do
    unless capture do
      return ← rejectScope w sites ("one" :: path) "capture"
        s!"Cannot select a row of '{q.id}' here. Use 'require one' only in the original Workflow.atomic request scope."
    empty.checkSerial w (sites.child 0) ("empty" :: path) inside false
    many.checkSerial w (sites.child 1) ("many" :: path) inside false
    next.checkSerial w (sites.child 2) ("one" :: path) inside false
  | .perform _ a b => do
    a.checkSerial w (sites.child 0) ("accepted" :: path) inside capture
    b.checkSerial w (sites.child 1) ("declined" :: path) inside capture
  | .choice _ a b | .matchText _ _ a b => do
    a.checkSerial w (sites.child 0) ("then" :: path) inside capture
    b.checkSerial w (sites.child 1) ("else" :: path) inside capture
  | .forEach _ q .. => rejectScope w sites ("for" :: path) "iteration"
      s!"Cannot iterate '{q.id}' in an atomic workflow. Use 'require one' for a singleton or move iteration to a separate workflow."
  | .parallel .. => rejectScope w sites ("parallel" :: path) "parallel"
      "Atomic workflows execute serially. Sequence these branches or separate their transactions."
  | .effect spec => checkEffect w sites path spec
  | .invokeProcess .. | .ownedWork .. | .projectedWork .. | .scopedWork .. | .sendExchange .. =>
    rejectScope w sites path "containsExternalInteraction"
      "A child process or external interaction needs a separate workflow outside the transaction."
  | .performInto .. | .boundChoice .. => rejectScope w sites path "continuation"
      "A transaction cannot consume continuation bindings. Use a request field or a direct guard."

/-- Check the declaration without linking, solving or running tasks. Visit the
body before generated continuation labels so a wait is reported at its cause. -/
def validateScopes (w : Workflow input result) : Except ScopeDiagnostic Unit := do
  if w.isolations.isEmpty then return
  w.body.checkSerial w w.sites ["body"] false w.atomicIsolation?.isSome
  if w.durability == .optional && w.body.hasSaga then
    return ← rejectScope w .empty ["durability"] "sagaDurability" "A saga needs durable recovery. Set durability to .required."
  if w.durability == .required && w.atomicIsolation?.isSome then
    return ← rejectScope w .empty ["durability"] "wholeAttemptDurability"
      "A whole-workflow transaction cannot be durable. For durable execution use lexical atomic blocks."
  if (w.durability == .optional && w.recovery != .ephemeral) ||
      (w.durability == .required && w.recovery == .restartAttempt) then
    return ← rejectScope w .empty ["recovery"] "recovery"
      "Use .ephemeral for an optional transaction or .continueAttempt for durable atomic blocks."
  unless w.continuations.isEmpty do
    return ← rejectScope w .empty ["continuations"] "crossesDurableBoundary"
      "Atomic workflows cannot resume at a continuation. Separate the resumable work."
  if w.finalizer.isSome then
    return ← rejectScope w .empty ["finalizer"] "finalizer"
      "Atomic workflows cannot register cancellation finalizers. Move cleanup to the owning process."

/-- Shared text boundary for linking, reference execution and HTTP admission. -/
def checkScopes (w : Workflow input result) : Except String Unit :=
  w.validateScopes.mapError toString

end Workflow

/-- One effect requested from a Lean interpreter. -/
inductive Workflow.Step where
  /-- Test for a row in the supplied scope. -/
  | existsRow {s : Schema} {root : Entity s} (query : IR.PointRead root) (key : EntityKey root)
  /-- Evaluate and commit one typed command. -/
  | call {s : Schema} {root : Entity s} {cmd : Schema} {result : EnumSchema} {event : Events}
      (op : Transition root cmd result event) (key : EntityKey root)
      (command : Record cmd.shape)

/-- The outcome retains the distinction between return and authored failure. -/
structure Workflow.Terminal (result : EnumSchema) where
  /-- Domain result of either exit. -/
  outcome : Case result
  /-- True only for an explicit fail instruction. -/
  failed : Bool

/-- Reject policies that the finite in-memory interpreter cannot guarantee. -/
def Workflow.checkLocal (limits : IR.Process.WorkLimits) (join : IR.Process.JoinPolicy)
    (count : Nat) : Except String Unit := do
  limits.check
  if count < 2 || count > limits.maximumItems || count > limits.maximumStartsPerActivation ||
      limits.minimumParallelism != 1 || !limits.capacityDomains.isEmpty then
    throw "unsupported local fork limits"
  unless join.failure == .excludeFailed && join.cancellation == .awaitRemaining &&
      join.order == .branchIdentity && join.winners.isNone && join.onCancellation.isNone do
    throw "unsupported local join policy"
  if join.mode matches .eventScope _ then throw "event scope requires scheduled branches"
  let need := join.mode.threshold count
  if need == 0 || need > count then throw "invalid join threshold"

private abbrev Workflow.Access := String × String × Bool
-- Remember a second distinct reader. With interleaved keys a later write
-- can belong to the first reader and still conflict with the second.
private inductive Workflow.Ownership where
  | exclusive (first : Nat) (writes : Bool)
  | shared (first other : Nat)

private abbrev Workflow.Owners := Std.HashMap (String × String) Ownership

private def Workflow.claim (owners : Owners) (index : Nat) (accesses : List Access)
    (same : Nat → Bool := (· == index)) : Except String Owners := do
  let mut seen := owners
  for (root, key, write) in accesses do
    let conflict := fun (earlier : Nat) => s!"parallel work conflicts on entity '{root}' at positions {earlier} and {index}"
    let current := seen.getD (root, key) (.exclusive index false)
    match current with
    | .exclusive first writes =>
      if same first then
        seen := seen.insert (root, key) (.exclusive first (writes || write))
      else if writes || write then throw (conflict first)
      else seen := seen.insert (root, key) (.shared first index)
    | .shared first other =>
      if write then throw (conflict (if same first then other else first))
  return seen

-- Check all possible paths, including a compensation payload or conflict
-- reached only after other commits. Key equality is scoped to the root.
private def Workflow.Task.access (request : Record input) :
    Task input → Except String (Option Access)
  | .forward .. => throw "bound arguments require a process adapter"
  | .someRows .. => pure none
  | .read (root := root) _ key policy => do
    if policy.isSome then throw "read policy requires an adapter"
    return some (root.id, key.read request, false)
  | .invoke (root := root) op key expr => do
    unless (op.input.violations (expr.eval request ())).isEmpty do
      throw s!"{op.id}: invalid workflow command"
    return some (root.id, key.read request, true)

private def Workflow.checkAccess {i : Shape} (request : Record i) (task : Workflow.Task i) :
    Except String (Option Access) := do
  let some access ← task.access request | return none
  unless Get.validPartition access.2.1 do throw "invalid workflow key"
  return some access

-- The workflow owns admission even when no downstream command consumes the
-- refined field. Child requests use the same check once their row is known.
private def Workflow.checkInput (s : Schema) (request : Record s.shape) : Except String Unit := do
  let contract : InputContract s := {}
  if let rule :: _ := contract.violations request then
    throw s!"{rule.code}: {rule.message}"

-- Row-derived keys and payloads become available only after a complete read.
private def Workflow.checkBody {i : Shape} {result : EnumSchema} (request : Record i) (inParallelRow : Bool) :
    Workflow.Body i result → Except String (List Access)
  | .saga _ body _ undo next => do
    return (← checkBody request inParallelRow body) ++ (← checkBody request inParallelRow undo) ++
      (← checkBody request inParallelRow next)
  | .atomic _ body next => do
    return (← checkBody request inParallelRow body) ++ (← checkBody request inParallelRow next)
  | .rollback _ handler => checkBody request inParallelRow handler
  | .done _ | .fail _ | .advance => pure []
  | .fetch _ _ _ next | .nonempty _ _ _ next => checkBody request inParallelRow next
  | .forEach _ _ policy _ next => do
    discard policy.lower
    checkBody request inParallelRow next
  | .invokeProcess (params := params) _ entry blocks _ args _ _ next => do
    unless blocks.isEmpty do throw "suspended child requires a scheduler"
    unless inParallelRow && (next matches .advance) do throw "expected a single partition child"
    let child := args.eval request ()
    checkInput params child
    checkBody child true entry
  | .one _ _ empty many _ => do
    -- Only the success continuation depends on the observed row.
    return (← checkBody request inParallelRow empty) ++ (← checkBody request inParallelRow many)
  | .sendExchange .. | .boundChoice .. | .performInto .. | .ownedWork .. | .projectedWork .. | .scopedWork .. | .effect _ => throw "workflow requires a process adapter"
  | .perform task yes no => do
    let access ← checkAccess request task
    return access.toList ++ (← checkBody request inParallelRow no) ++ (← checkBody request inParallelRow yes)
  | .choice _ yes no | .matchText _ _ yes no => do
    return (← checkBody request inParallelRow no) ++ (← checkBody request inParallelRow yes)
  | .parallel branches limits join yes no => do
    if inParallelRow then throw "nested parallel work is unsupported"
    Workflow.checkLocal limits join branches.length
    let mut seen : Owners := {}
    let mut names := []
    for branch in branches, index in [:branches.length] do
      if !Get.validPartition branch.id || branch.tasks.isEmpty || branch.capacity.isSome ||
          names.contains branch.id then throw "invalid local branch"
      names := branch.id :: names
      seen ← claim seen index (← branch.tasks.filterMapM (checkAccess request))
    return (← checkBody request inParallelRow no) ++ (← checkBody request inParallelRow yes)

/-- Validate all local inputs and potential cross-branch write conflicts
without invoking any adapter. Local forks may share read-only rows. -/
def Workflow.preflight (w : Workflow input result) (request : Record input.shape) : Except String Unit := do
  w.checkScopes
  checkInput input request
  unless (!w.isolations.isEmpty || (w.durability == .optional && w.recovery == .ephemeral)) &&
      w.finalizer.isNone && w.continuations.isEmpty do
    throw "workflow requires a scheduler"
  discard <| checkBody request false w.body

/-- The reader receives a typed declaration, trusted scope and evaluated
parameters. Failures belong to the host monad, never to an empty bag. -/
abbrev Workflow.Reader (m : Type → Type) :=
  ∀ {db : Catalog} {params row : Shape}, CatalogQuery db params row → String →
    Record params → m (List (Record row))

/-- Assign each position to the earliest batch that has space and follows
its key's previous occurrence. A busy key cannot block other eligible rows.
Batch contents retain input order, which also fixes rejection precedence. -/
def Workflow.keyedBatches (limit : Nat) (keys : Array String) : Except String (Array (Array Nat)) := do
  Iteration.checkLimit limit
  let mut next : Std.HashMap String Nat := {}
  let mut batches : Array (Array Nat) := #[]
  let mut first := 0
  for key in keys, index in [:keys.size] do
    -- Use the same ASCII range on every target, including VT and FF.
    if key.all (fun c => c == ' ' || ('\t' <= c && c <= '\r')) then
      throw s!"blank iteration key at position {index}"
    let batch := max first (next.getD key 0)
    if batch == batches.size then batches := batches.push #[]
    batches := batches.modify batch (·.push index)
    next := next.insert key (batch + 1)
    for _ in [first:batches.size] do
      if batches[first]!.size < limit then break
      first := first + 1
  return batches

/-- Execute the finite profile using the canonical branch order as a reference
schedule. An adapter exception exits the process without taking a rejection edge.
The reference interpreter rejects durable instructions before executing them.
`onKeyedBatch` observes the binding and original positions after a keyed
batch drains, including a domain rejection. It does not run on a fault. -/
private def Workflow.interpret [Monad m] [MonadExceptOf String m] (beginScope : Option (m (m Unit))) (w : Workflow input result) (partition : String)
    (request : Record input.shape) (step : Step → m Bool)
    (read : Reader m := fun _ _ _ => throwThe String "missing workflow query reader")
    (onKeyedBatch : String → Array Nat → m Unit := fun _ _ => pure ()) :
    m (Terminal result) := do
  if !w.isolations.isEmpty && beginScope.isNone then throwThe String "atomic workflow requires a transaction interpreter"
  ofExcept (w.preflight request)
  let rollback ← match w.atomicIsolation?, beginScope with
    | some _, some save => save
    | _, _ => pure (pure ())
  let some result ← go rollback request {} w.body | throwThe String "advance outside iteration"
  return result
where
  perform {i : Shape} (x : Record i) : Task i → m Bool
    | .forward .. => throwThe String "bound arguments require a process adapter"
    | .someRows q args => do return !(← read q partition (args.eval x ())).isEmpty
    | .read q k none => step (.existsRow q ⟨partition, k.read x⟩)
    | .read _ _ (some _) => throwThe String "read policy requires an adapter"
    | .invoke op k expr => step (.call op ⟨partition, k.read x⟩ (expr.eval x ()))
  -- Only the heterogeneous store erases row types. The linker verifies every
  -- consumer refers to the exact producer. Reusing a name never re-runs SQL.
  observation (bags : Std.TreeMap String (List Json) compare) (name : String) : m (List Json) := do
    let some data := bags[name]? | throwThe String s!"unbound query result '{name}'"
    return data
  go {i : Shape} {result : EnumSchema} (undo : m Unit) (x : Record i) (bags : Std.TreeMap String (List Json) compare) :
      Body i result → m (Option (Terminal result))
    | .advance => pure none
    | .done value => pure (some ⟨value, false⟩)
    | .fail value => do
      undo
      return some ⟨value, true⟩
    | .saga _ body _ correction next => do
      let some save := beginScope | throwThe String "missing saga interpreter"
      if let some exit ← go (← save) x bags body then return some exit
      let exit ← go undo x bags next
      if exit.any (·.failed) then
        if let some intervention ← go (← save) x bags correction then
          -- A refused correction takes precedence and stops older corrections.
          return some {intervention with failed := false}
      return exit
    | .atomic _ body next => do
      let some save := beginScope | throwThe String "missing transaction interpreter"
      if let some exit ← go (← save) x bags body then return some exit
      go undo x bags next
    | .rollback _ handler => do
      if beginScope.isNone then throwThe String "rollback outside an atomic block"
      undo
      go (pure ()) x bags handler
    | .fetch (row := row) name q args next => do
      let rows ← read q partition (args.eval x ())
      go undo x (bags.insert name (rows.map (encode row))) next
    | .nonempty name _ empty next => do
      let data ← observation bags name
      if data.isEmpty then return some ⟨empty, false⟩
      go undo x bags next
    | .one (row := row) name _ empty multiple next => do
      let data ← observation bags name
      match data with
      | [] => go undo x bags empty
      | [item] =>
        let value ← ofExcept (decode row item)
        discard <| ofExcept (checkBody (value, x) false next)
        go undo (value, x) bags next
      | _ => go undo x bags multiple
    | .forEach (row := row) name _ policy action next => do
      let data ← observation bags name
      let rows ← ofExcept (data.mapM (decode row))
      let keys := match policy with
        | .partitioned _ key => (rows.map key.read).toArray
        | _ => #[]
      let mut seen : Owners := {}
      for value in rows, index in [:rows.length] do
        let accesses ← ofExcept (checkBody (value, x) (!(policy matches .sequential)) action)
        match policy with
        | .sequential => pure ()
        | .parallel _ => seen ← ofExcept (claim seen index accesses)
        | .partitioned .. => seen ← ofExcept (claim seen index accesses (keys[·]! == keys[index]!))
      -- Each admitted batch drains in position order, even after a failure.
      -- A fault outranks a domain exit and the earliest position breaks ties.
      let runBatch := fun (batch : Array (Record row)) => do
        let mut outcome := none
        let mut fault := none
        for value in batch do
          let exit ← tryCatchThe String (Except.ok <$> go undo (value, x) bags action)
            (fun error => pure (.error error))
          match exit with
          | .error error => fault := fault.orElse fun _ => some error
          | .ok result => outcome := outcome.orElse fun _ => result
        if let some e := fault then throwThe String e
        pure outcome
      match policy with
      | .partitioned limit _ =>
        let batches ← ofExcept (keyedBatches limit keys)
        let values := rows.toArray
        for batch in batches do
          let items ← batch.mapM fun index => do
            let some value := values[index]? | throwThe String "invalid iteration position"
            pure value
          let outcome ← runBatch items
          onKeyedBatch name batch
          if let some exit := outcome then return some exit
      | _ =>
        let width := match policy with | .parallel n => n | _ => 1
        let mut batch := #[]
        for value in rows do
          batch := batch.push value
          if batch.size == width then
            if let some exit ← runBatch batch then return some exit
            batch := #[]
        if let some exit ← runBatch batch then return some exit
      go undo x bags next
    | .invokeProcess _ entry _ _ args accepted rejected next => do
      let some child ← go undo (args.eval x ()) {} entry | throwThe String "child did not terminate"
      if child.failed || child.outcome.wire != accepted.wire then return some ⟨rejected, false⟩
      go undo x bags next
    | .perform task yes no => do if ← perform x task then go undo x bags yes else go undo x bags no
    | .choice test yes no => if test.eval x () then go undo x bags yes else go undo x bags no
    | .matchText key pattern yes no => if key.read x == pattern then go undo x bags yes else go undo x bags no
    | .sendExchange .. | .boundChoice .. | .performInto .. | .ownedWork .. | .projectedWork .. | .scopedWork .. | .effect _ => throwThe String "workflow requires a process adapter"
    | .parallel branches _ join yes no => do
      let mut count := 0
      for b in branches.mergeSort (fun a b => a.id ≤ b.id) do
        if (← b.tasks.allM (perform x)) then count := count + 1
      if count >= join.mode.threshold branches.length then go undo x bags yes else go undo x bags no

/-- Execute an unscoped workflow. A transactional program requires `runAtomic`. -/
def Workflow.run [Monad m] [MonadExceptOf String m] (w : Workflow input result) (partition : String)
    (request : Record input.shape) (step : Step → m Bool)
    (read : Reader m := fun _ _ _ => throwThe String "missing workflow query reader")
    (onKeyedBatch : String → Array Nat → m Unit := fun _ _ => pure ()) :
    m (Terminal result) :=
  interpret none w partition request step read onKeyedBatch

/-- Each block takes a private snapshot of the state reached so far.
An explicit abort restores that snapshot before its handler runs.
This oracle reports adapter errors without a state. Live tests cover the
persisted prefix after faults, cancellation and concurrent observations. -/
def Workflow.runAtomic {σ : Type} (w : Workflow input result) (partition : String)
    (request : Record input.shape) (initial : σ)
    (step : Step → StateT σ (Except String) Bool)
    (read : Reader (StateT σ (Except String)) := fun _ _ _ => throw "missing workflow query reader") :
    Except String (Terminal result × σ) := do
  if w.isolations.isEmpty then throw "expected an atomic workflow"
  let save : StateT σ (Except String) (StateT σ (Except String) Unit) := do
    let before ← get
    return set before
  (interpret (some save) w partition request step read).run initial

/-- Keep each workflow's own indices when collecting heterogeneous definitions. -/
inductive Workflow.Packed where
  /-- Capture the full input schema, including refinements, alongside the result and body. -/
  | pack {input : Schema} {result : EnumSchema} (definition : Workflow input result)

instance : CoeOut (Workflow input result) Workflow.Packed := ⟨.pack⟩

/-- A POST can create a row, decide a command or start a workflow. -/
inductive Mutation where
  /-- Initialize a fresh identity under the application scope. -/
  | create {s : Schema} {root : Entity s} (definition : IR.Create root)
  /-- Invoke a single transition on the selected root. -/
  | command {s : Schema} {root : Entity s} {cmd : Schema} {result : EnumSchema} {event : Events}
      (definition : Transition root cmd result event)
  /-- Execute an entire finite workflow. -/
  | workflow (definition : Workflow.Packed)

instance : CoeOut (IR.Create root) Mutation := ⟨.create⟩
instance : CoeOut (Transition root cmd result event) Mutation := ⟨.command⟩
instance : CoeOut (Workflow input result) Mutation := ⟨fun w => .workflow (.pack w)⟩

/-- A protocol binding stores a definition, never a caller-supplied ID pair. -/
inductive Handler where
  /-- Project a single row. -/
  | query {s : Schema} {root : Entity s} (definition : IR.PointRead root)
  /-- Read a bag with named parameters and a host-supplied partition. -/
  | catalog {db : Catalog} {params result : Shape} (query : CatalogQuery db params result)
  /-- Execute a creation, command or workflow. -/
  | mutation (definition : Mutation)

instance : CoeOut (IR.PointRead root) Handler := ⟨.query⟩
instance : CoeOut (CatalogQuery db params result) Handler := ⟨.catalog⟩
instance : Coe Mutation Handler := ⟨.mutation⟩

/-- A transition returning an observation of its own committed row.
The command input and error encoding belong to the transport. -/
structure Service.Action (root : Entity s) (cmd : Schema) (result : EnumSchema) (event : Events) where
  /-- Stable identity within the service. -/
  id : String
  /-- Behavior responsible for the commit. -/
  command : Transition root cmd result event
  /-- Exact point projection on that root. -/
  query : IR.PointRead root

/-- Pair a command and its success result without choosing a transport. -/
def Service.action (id : String) (command : Transition root cmd result event)
    (query : IR.PointRead root) : Service.Action root cmd result event :=
  ⟨id, command, query⟩

/-- A keyed workflow and its singleton result in one atomic attempt. -/
structure Service.Transaction (param : String) (result : EnumSchema) (db : Catalog) (row : Shape) where
  /-- Stable identity within the service. -/
  id : String
  /-- Atomic process owning the commit or abort decision. -/
  process : Workflow (Shape.field param text .nil) result
  /-- Result read in the same attempt with the same key. -/
  query : CatalogQuery db (.field param text .nil) row

/-- Require the same logical key on the process and result query. -/
def Service.transaction (id : String) (process : Workflow (Shape.field param text .nil) result)
    (query : CatalogQuery db (.field param text .nil) row) : Service.Transaction param result db row :=
  ⟨id, process, query⟩

/-- Transport-independent contracts. Direct calls retain their native result.
A projection, a full decision and a workflow admission are separate disclosures. -/
inductive Service.Operation where
  /-- Native result of a creation, point read, command, relation or workflow. -/
  | invoke (id : String) (handler : Handler)
  /-- Expose the whole transition decision. -/
  | decision {s : Schema} {root : Binding s} {cmd : Schema} {event : Events} {outcome : Contract}
      (id : String) (command : Command root cmd event outcome)
  /-- Return a projected commit. -/
  | action {s : Schema} {root : Entity s} {cmd : Schema} {result : EnumSchema} {event : Events}
      (op : Service.Action root cmd result event)
  /-- Return a singleton observation in the same transaction. -/
  | transaction {param : String} {result : EnumSchema} {db : Catalog} {row : Shape}
      (op : Service.Transaction param result db row)
  /-- Project a relation. This does not expose its raw rows. -/
  | view {db : Catalog} {param : String} {row : Shape}
      (id : String) (query : CatalogQuery db (.field param text .nil) row)
  /-- Start and observe a workflow without exposing direct execution. -/
  | admit {input : Schema} {result : EnumSchema} (id : String) (process : Workflow input result)

instance : CoeOut (Service.Action root cmd result event) Service.Operation := ⟨.action⟩
instance : CoeOut (Service.Transaction param result db row) Service.Operation := ⟨.transaction⟩

/-- Explicit boundary of the portable application. Multiple protocols can
bind one member. Declaring a member does not register a route. -/
structure Service where
  /-- Stable service identity independent of API names. -/
  id : String
  /-- Version of the offered operation set. -/
  revision : Nat
  /-- Nonempty, canonicalized by unique operation ID during linking. -/
  operations : List Service.Operation

/-- Only HTTP command routes map cases. Queries, creates and workflows use
the adapter's fixed response conventions. -/
abbrev Handler.Responses : Handler → Type
  | .mutation (.command (result := result) _) => ClosedResponses result
  | _ => Unit

/-- A resource command either consumes a JSON command object or accepts
no body and supplies this complete, statically typed record. -/
inductive HttpInput (cmd : Schema) where
  /-- Admit a request object against the command schema. -/
  | json
  /-- Reject any request body and use the authored command. -/
  | fixed (value : Record cmd.shape)

/-- Domain rejections disclose the outcome code alone or include the
HTTP status in the body. Neither form discloses the rejected state. -/
inductive ErrorBody where
  /-- Return only the outcome code. -/
  | code
  /-- Include the HTTP status alongside the outcome code. -/
  | problem
  deriving BEq, Lean.ToJson

/-- A public request identity and its observation contract. The request
identity travels alongside the workflow input and never enters its body. -/
structure HttpAdmission (result : EnumSchema) where
  /-- Required request field for retry identity in the deployment scope. -/
  identity : String
  /-- Generated client method for the read-only operation. -/
  pollName : String
  /-- A single {id} captures the operation ID returned at admission. -/
  pollPath : String
  /-- Publish a status for this outcome or mask it as an execution failure. -/
  status : Case result → Option String

/-- Result shape for reusable projections, derived from the query declaration. -/
abbrev CatalogQuery.output (_ : CatalogQuery db params result) := result

/-- A projection of one ordered collection, optionally nested in a record.
The exact catalog query is a type index, so two queries with identical
output shapes cannot be substituted at the endpoint. The collection is
already present in the result. This introduces no additional read. -/
structure OrderedView (query : CatalogQuery db params root) where
  /-- Element shape inferred from the collection selector. -/
  {item : Shape}
  /-- Collection on the root, possibly under required objects. -/
  collection : Path root (.collection item)
  /-- Stable ascending UTF-16 ordinal order. Preserve bag multiplicity. -/
  orderBy : Path item text
  /-- Optional leading numeric sort key, highest first. The text path breaks ties. -/
  descending? : Option (Path item integer) := none
  /-- Apply after sorting and before charging the response budget. -/
  take? : Option Nat := none
  /-- Projection applied to each occurrence. -/
  columns : RecordProjection item
  /-- A named collection alongside root fields, or just the array if absent. -/
  parent : Option (String × RecordProjection root) := none

/-- Inspect the captured declaration before linking it to a versioned target. -/
def OrderedView.query {q : CatalogQuery db params root} (_ : OrderedView q) := q

/-- A supplied response budget or an instruction to inherit this field.
Numeric literals include zero, which linking diagnoses as invalid. -/
inductive ViewLimit where
  /-- Use the next enclosing policy. -/
  | inheritDefault
  /-- Inclusive cap, validated as a positive unsigned 64-bit value. -/
  | cap (value : Nat)
  deriving Inhabited, Repr

instance : OfNat ViewLimit n := ⟨.cap n⟩
instance : Coe Nat ViewLimit := ⟨.cap⟩

/-- Independent HTTP response budgets. Omitted fields inherit separately.
Exceeding either rejects the complete reply. Query acquisition has its own limits. -/
structure ViewLimits (α : Type := ViewLimit) [Inhabited α] where
  /-- Inclusive total across the sorted collection and any mapped items. -/
  maxRows : α := default
  /-- Inclusive maximum compact web JSON size in UTF-8 bytes. -/
  maxBytes : α := default
  deriving Repr

/-- Defaults shared by application and API declarations. Only views consume
these budgets. A query's revision always comes from its typed declaration. -/
structure ApiDefaults where
  /-- Omit either budget to retain the enclosing value. -/
  viewLimits : ViewLimits := {}

/-- The declaration that supplied one effective response budget. -/
inductive LimitSource where
  /-- Built-in HTTP profile. -/
  | framework
  /-- Application-wide default. -/
  | application
  /-- Default on the containing API. -/
  | api (name : String)
  /-- Local override on the named endpoint. -/
  | endpoint (name : String)
  /-- Independent per-key result budget. -/
  | materialization (name : String)
  deriving Inhabited, Repr, BEq

private def LimitSource.describe : LimitSource → String
  | .framework => "framework"
  | .application => "application"
  | .api name => s!"API '{name}'"
  | .endpoint name => s!"endpoint '{name}'"
  | .materialization name => s!"materialization '{name}'"

/-- An effective budget with authoring provenance, available before encoding. -/
structure EffectiveLimit where
  /-- Inclusive count or size in UTF-8 bytes. -/
  value : Nat
  /-- Highest-precedence declaration for this field. -/
  source : LimitSource
  deriving Inhabited, Repr, BEq

/-- Default HTTP response profile. This counts emitted items and encoded
bytes, independent of the storage adapter's decoded-value budget. -/
def ViewLimits.framework : ViewLimits EffectiveLimit :=
  { maxRows := ⟨1000, .framework⟩, maxBytes := ⟨1_000_000, .framework⟩ }

/-- Apply one scope without mutating siblings. Validate every explicit
setting, including defaults shadowed by more specific declarations. -/
def ViewLimits.overlay (base : ViewLimits EffectiveLimit) (settings : ViewLimits)
    (source : LimitSource) : Except String (ViewLimits EffectiveLimit) := do
  let select (field : String) (setting : ViewLimit) (inherited : EffectiveLimit) := do
    match setting with
    | .inheritDefault => pure inherited
    | .cap value =>
      unless 0 < value && value < 2^64 do
        throw s!"{source.describe}: {field} must be a positive 64-bit view limit, got {value}"
      pure ⟨value, source⟩
  return { maxRows := ← select "maxRows" settings.maxRows base.maxRows
           maxBytes := ← select "maxBytes" settings.maxBytes base.maxBytes }

/-- HTTP methods supported by the current portable profile. -/
inductive IR.Application.Method where
  /-- Fetch a projection without issuing commands. -/
  | get
  /-- Supply a request for a query, creation, command or workflow. -/
  | post
  deriving BEq, Repr, Lean.ToJson

-- HTTP presentation must not reinterpret an authored transaction exit.
-- A normal 4xx can only occur before the first command (including receipts).
private def Workflow.Body.compatible (method : IR.Application.Method) (success : Case r → Bool)
    (issued : Bool) : Body i r → Bool
  | .done c => !issued || success c
  | .fail c => !success c
  | .fetch _ _ _ next => next.compatible method success issued
  | .nonempty _ _ empty next =>
    (!issued || success empty) && next.compatible method success issued
  | .one _ _ empty many next =>
    empty.compatible method success issued && many.compatible method success issued &&
      next.compatible method success issued
  | .perform task yes no =>
    let writes := task matches .invoke ..
    (!writes || method == .post) &&
      yes.compatible method success (issued || writes) && no.compatible method success (issued || writes)
  | .choice _ a b | .matchText _ _ a b =>
    a.compatible method success issued && b.compatible method success issued
  | _ => false

/-- Require whole-attempt execution, read-only GET and explicit aborts
for client errors after the first command. Checks every reachable exit. -/
def Workflow.checkTransaction (w : Workflow input result) (method : IR.Application.Method)
    (responses : ClosedResponses result) : Except String Unit := do
  w.checkScopes
  let success (c : Case result) := responses.entries.any fun (k, n) => k == c && n == 200
  unless w.atomicIsolation?.isSome && w.body.compatible method success false do
    throw "expected a whole atomic workflow, read-only GET and explicit aborts for command failures"

/-- Group a flat query into ordered records with one nested collection.
The list applies visibility and take after computing all rows. Detail
selects an individual group from the same computation before either filter. -/
structure GroupedView (query : CatalogQuery db params row) where
  /-- Group identifier and ascending ordinal tie breaker. -/
  key : Path row text
  /-- Highest rank comes first. -/
  descending : Path row integer
  /-- Whether the group is eligible for the list. -/
  visible : Path row flag
  /-- Invariant fields within a group. -/
  header : RecordProjection row
  /-- Name of the child array. -/
  collection : String
  /-- Unique child key within each group, ascending UTF-16 ordinal. -/
  orderBy : Path row text
  /-- Per-child output fields. -/
  columns : RecordProjection row
  /-- Maximum number of visible groups to return in the list. -/
  take : Nat

/-- A keyed integer resource. Each key occupies one trailing URL segment.
The deployment must grant replacement of this exact logical field. -/
structure IR.Application.Correction where
  /-- Unique public endpoint name. -/
  name : String
  /-- Static URL before the ordered text keys. -/
  base : String
  /-- Exact catalog source. -/
  subject : IR.Ref
  /-- Direct text fields in key order. -/
  keys : List String
  /-- Stored logical integer to read or replace. -/
  field : String
  /-- Single JSON member of both request and response. -/
  label : String
  /-- Inclusive lower bound. -/
  minimum : Int
  /-- Inclusive upper bound. -/
  maximum : Int
  deriving BEq, Lean.ToJson

/-- Explicitly expose a typed definition through one protocol. -/
inductive Endpoint where
  /-- Paired list and detail over a deployment-local read. Detail appends the group ID. -/
  | grouped {db : Catalog} {params row : Shape} {query : CatalogQuery db params row}
      (name path : String) (view : GroupedView query) (limits : ViewLimits := {})
  /-- GET and PUT one integer on an existing row. Append one path segment per key.
  The binding is available only on a deployment with explicit replacement authority. -/
  | correction {s : Schema} (name base : String) (source : Entity s)
      (keys : List (Path s.shape text)) (field : Path s.shape integer)
      (label : String) (minimum maximum : Int)
  /-- Read a maintained query result by identity. Deployment must supply its store. -/
  | materialized (name path : String) (view : Storage.Materialization)
  /-- Read the delivered occurrence collection of this exact stream. -/
  | streamGet (name path : String) (view : Storage.StreamView)
  /-- Expose a full decision including the resulting state, events and references.
  Declared entities take the partition from the URL on this explicit binding only. -/
  | decision {s : Schema} {root : Binding s} {cmd : Schema} {event : Events} {outcome : Contract}
      (name path : String) (op : Command root cmd event outcome) (responses : Responses outcome)
  /-- A bodyless command returning the projected row on success in the application scope. -/
  | projected {s : Schema} {root : Entity s} {result : EnumSchema} {event : Events}
      (name path : String) (op : Transition root Shape.nil result event)
      (responses : ClosedResponses result) (query : IR.PointRead root)
  /-- POST to an existing entity. Project the committed snapshot using a
  query on that exact root. The request never selects the partition. -/
  | action {s : Schema} {root : Entity s} {cmd : Schema} {result : EnumSchema} {event : Events}
      (name path : String) (op : Transition root cmd result event) (input : HttpInput cmd)
      (responses : ClosedResponses result) (query : IR.PointRead root) (errors : ErrorBody)
      (member? : Option String := none)
  /-- Bind the path key to both the workflow and the final singleton query.
  Only a successful terminal with one projected row can commit. -/
  | transaction {db : Catalog} {param : String} {row : Shape} {result : EnumSchema}
      (name : String) (method : IR.Application.Method) (path : String)
      (process : Workflow (Shape.field param text .nil) result) (responses : ClosedResponses result)
      (query : CatalogQuery db (.field param text .nil) row) (member? : Option String := none)
  /-- Admit a flat JSON request under a separate text identity and expose one
  read-only polling route. The HTTP profile accepts nonblank text and signed
  32-bit integers. Lowering evaluates the projection once per result case.
  A missing status masks the case as an execution failure. -/
  | asyncWorkflow {input : Schema} {result : EnumSchema}
      (name path : String) (process : Workflow input result)
      (policy : HttpAdmission result)
  /-- GET the view's own single-root query. The path ID supplies its sole
  text parameter. Missing roots return 404. Projected integers must fit
  the signed 32-bit HTTP profile. -/
  | view {db : Catalog} {param : String} {result : Shape}
      {query : CatalogQuery db (.field param text .nil) result}
      (name path : String) (projection : OrderedView query) (limits : ViewLimits := {})
  /-- HTTP derives the method from the definition. Prefer the checked get/post helpers. -/
  | http (name path : String) (handler : Handler) (responses : handler.Responses)
  /-- Standard input/output method name and the definition to execute. -/
  | jsonLines (method : String) (handler : Handler)

/-- A handler determines the supported verb and the type of its response
mapping. Applying a route name and template immediately produces an Endpoint.
Authoring functions never enter the linked application. -/
structure HttpHandler (method : IR.Application.Method) where
  private mk ::
  /-- Exact response table required by this operation, or Unit. -/
  Responses : Type
  /-- Specialize the operation to a named route. -/
  bind : String → String → Responses → Endpoint

instance : Coe Storage.StreamView (HttpHandler .get) :=
  ⟨fun v => ⟨Unit, fun name path _ => .streamGet name path v⟩⟩

instance : Coe Storage.Materialization (HttpHandler .get) :=
  ⟨fun v => ⟨Unit, fun name path _ => .materialized name path v⟩⟩

instance : CoeOut (IR.PointRead root) (HttpHandler .get) :=
  ⟨fun q => ⟨Unit, fun name path _ => .http name path (.query q) ()⟩⟩

instance : Coe Mutation (HttpHandler .post) :=
  ⟨fun m => ⟨(Handler.mutation m).Responses, fun name path codes =>
    .http name path (.mutation m) codes⟩⟩

instance : CoeOut (CatalogQuery db params result) (HttpHandler .post) :=
  ⟨fun q => ⟨Unit, fun name path _ => .http name path (.catalog q) ()⟩⟩

/-- Return a point projection of the same entity on a successful POST. -/
def HttpHandler.action (op : Transition root cmd result event) (input : HttpInput cmd)
    (query : IR.PointRead root) (errors : ErrorBody := .code) : HttpHandler .post :=
  ⟨ClosedResponses result, fun name path codes => .action name path op input codes query errors⟩

/-- Return a single transactional query result. The verb is supplied by the
route. The linker checks read-only execution for every GET branch. -/
def HttpHandler.transaction (process : Workflow (Shape.field param text .nil) result)
    (query : CatalogQuery db (.field param text .nil) row) : HttpHandler method :=
  ⟨ClosedResponses result, fun name path codes => .transaction name method path process codes query⟩

/-- Present a service action with the command body and rejection format chosen here. -/
def HttpHandler.invoke (op : Service.Action root cmd result event) (input : HttpInput cmd)
    (errors : ErrorBody := .code) : HttpHandler .post :=
  ⟨ClosedResponses result, fun name path codes =>
    .action name path op.command input codes op.query errors (some op.id)⟩

/-- Present an atomic operation. The GET binding additionally requires a read-only process. -/
def HttpHandler.atomic (op : Service.Transaction param result db row) : HttpHandler method :=
  ⟨ClosedResponses result, fun name path codes =>
    .transaction name method path op.process codes op.query (some op.id)⟩

/-- Bind an ordered view with optional endpoint-specific limits. -/
def HttpHandler.view {query : CatalogQuery db (.field param text .nil) result}
    (projection : OrderedView query) (limits : ViewLimits := {}) : HttpHandler .get :=
  ⟨Unit, fun name path _ => .view name path projection limits⟩

/-- Bind a point read, ordered view or read-only transaction. -/
def Endpoint.get (name path : String) (handler : HttpHandler .get)
    (responses : handler.Responses := by
      first | exact () | fail "a transaction GET requires respond { case => status, ... }") : Endpoint :=
  handler.bind name path responses

/-- Bind a named POST. Commands and transactions require the exact response
table for their outcome. Creates, raw queries and ordinary workflows omit it. -/
def Endpoint.post (name path : String) (handler : HttpHandler .post)
    (responses : handler.Responses := by
      first | exact () | fail "a command or transaction POST requires respond { case => status, ... }") : Endpoint :=
  handler.bind name path responses

/-- Bind a read-only POST with a JSON object of named query arguments. -/
def Endpoint.query (name path : String) (q : CatalogQuery db params result) : Endpoint :=
  .post name path q

/-- An ordered group of protocol bindings with its own policy scope.
API names identify authoring scopes and never prefix methods or routes. -/
structure Api where
  /-- Unique within an application. A single API may omit its name. -/
  name : String := "default"
  /-- Overrides on the application's defaults, resolved per field. -/
  defaults : ApiDefaults := {}
  /-- Protocol projections. Several endpoints may bind the same target. -/
  endpoints : List Endpoint

/-- One revision of a linked application. Entity state is scoped to this
application. Only explicitly bound operations are externally reachable. -/
structure Application where
  /-- Stable application identity, retained across compatible publication. -/
  id : String
  /-- Positive semantic revision, distinct from the digest of the artifact. -/
  revision : Nat
  /-- Trusted logical scope for workflows, reads and ordinary mutations. Creation
  templates must agree with this value. A full decision on a declared entity
  takes its partition explicitly from the HTTP path. Physical placement is separate. -/
  partition : String
  /-- Required atomicity, receipt and restart guarantees for each entity commit.
  Deployment selects the storage provider. Workflow durability is independent. -/
  repository : Repository
  /-- Each root is declared once. -/
  entities : List EntityModule := []
  /-- Parameterized read operations over independently deployed catalogs. -/
  queries : List CatalogQuery.Packed := []
  /-- Named control-flow trees over the operation catalog. -/
  workflows : List Workflow.Packed := []
  /-- Optional explicit operation boundary shared by all program transports.
  Without it existing direct bindings continue to select their definitions. -/
  service? : Option Service := none
  /-- Defaults inherited independently by every API in this application. -/
  defaults : ApiDefaults := {}
  /-- Ordered API declarations sharing one dispatch namespace. -/
  apis : List Api
  /-- Reject keys the local adapter cannot address. -/
  partitionValid : Get.validPartition partition = true := by decide

end Cohesive.Portable
