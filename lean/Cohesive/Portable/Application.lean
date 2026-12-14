import Cohesive.Portable.IR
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

/-- One HTTP code per case in declaration order. A change in case IDs or order invalidates stale tables. -/
structure ClosedResponses (e : EnumSchema) where
  /-- Case and HTTP status pairs for both applied and rejected outcomes. -/
  entries : List (Case e × Nat)
  /-- The case IDs must match the schema exactly once each, in declaration order. -/
  exhaustive : entries.map (·.1.id) = e.cases.map Prod.fst

/-- Text responses are retained for the earlier portable formats. -/
abbrev Responses : Contract → Type
  | .scalar .text => List (String × Nat)
  | .scalar (.enumeration e) => ClosedResponses e
  | _ => Empty

/-- A command path has one {id}. Declared entities also take {partition}
unless a collection supplies a fixed scope. -/
structure Post (o : Contract := text) where
  /-- Absolute path template. The router matches whole segments and ignores the query string. -/
  path : String
  /-- Map domain outcomes to statuses. Input diagnostics are handled before this table. -/
  responses : Responses o

/-- Legacy examples use external keys. Explicit entities derive keys from their rows. -/
inductive Binding (s : Schema) where
  /-- Supply keys separately from the state record, as in the Driver example. -/
  | external (id : String)
  /-- Derive keys from the root row and use references to project related keys. -/
  | declared (root : Entity s) (references : List (Reference root) := [])

instance : Coe String (Binding s) := ⟨.external⟩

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

/-- Match the native route grammar. Exactly one complete segment supplies the ID. -/
def Get.validPath (path : String) : Bool :=
  let parts := path.toList.splitOnP (· == '/')
  path.toList.head? == some '/' && parts.count "{id}".toList == 1 && parts.all fun part =>
    part == "{id}".toList || (part != ['.'] && part != ['.', '.'] &&
      part.all fun c => keyChar c || c == '.')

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

/-- Only a declared root has the typed partition and identity needed for a point read. -/
abbrev Binding.Get : Binding s → Type
  | .external _ => Empty
  | .declared root _ => Portable.Get root

/-- HTTP profile for a fixed-scope collection with a bodyless create and
command. Successful commands reuse the point read projection. Rejections return
the outcome wire token in a code field. -/
structure Collection {root : Entity s} (get : Get root) where
  /-- Initializer for the same root as the point read. -/
  create : IR.Create root
  /-- Literal POST path accepting no key or command fields. -/
  path : String
  /-- Prevent creating records that are unreachable through this binding. -/
  samePartition : root.partition.read create.initial = get.partition := by decide
  /-- The collection route contains only nonempty literal segments. -/
  pathValid : path.toList.head? = some '/' ∧
    ((path.toList.splitOnP (· == '/')).drop 1).all (fun p => Get.validPartition (String.ofList p)) = true := by decide

/-- Only an application with a point read can reuse its scope and result. -/
abbrev Binding.Collection : (b : Binding s) → Option b.Get → Type
  | .declared _ _, some get => Portable.Collection get
  | _, _ => Empty

/-- A transition with the state, seeds and guarantees required for verification.
Both linked commands and standalone applications use this same model. -/
structure TransitionModel (s c : Schema) (event outcome : Contract) where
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

/-- Standalone HTTP profile. Linked applications place protocol bindings
on endpoints instead. -/
structure SingleOperation (s c : Schema) (event outcome : Contract := text)
    extends TransitionModel s c event outcome where
  /-- Bind the command to an HTTP route and map outcomes to response statuses. -/
  post : Post outcome
  /-- Optional projection over the same root. A read reserves no stock and locks no future write. -/
  get : Option entity.Get := none
  /-- Opt in to server-generated IDs and projected command responses in the read scope. -/
  collection : Option (entity.Collection get) := none

/-- Both schema refinements and the application invariant must hold. -/
def TransitionModel.safe (app : TransitionModel s c e o) (x : Record s.shape) : Bool :=
  app.invariant.eval x () && (({} : InputContract s).violations x).isEmpty

/-- Search the finite tree of commands from a seed. Return the shortest prefix on
the first failing path. Rejected commands leave the snapshot unchanged, so their
suffixes are already covered by the remaining search at this node. -/
def SingleOperation.counterexample (app : SingleOperation s c e o) (commands : List (Record c.shape)) :
    Nat → Record s.shape → Option (List (Record c.shape))
  | 0, x => if app.safe x then none else some []
  | depth + 1, x =>
    if !app.safe x then some []
    else commands.findSome? fun cmd =>
      if !(app.input.violations cmd).isEmpty then none else
      match app.action.decide x cmd with
      | .error _ => none
      | .ok a => (app.counterexample commands depth a.after).map (cmd :: ·)

/-- Produce a differential test case for a typed snapshot and normalized command.
This runs the transition directly. The caller supplies valid inputs. Rejection retains
the original row and produces no events. Reference keys describe the resulting row. -/
def TransitionModel.fixture (app : TransitionModel s c e o) (x : Record s.shape) (y : Record c.shape) : Json :=
  let result := match app.action.decide x y with
    | .error r => (false, x, [], r)
    | .ok a => (true, a.after, a.emissions, a.outcome)
  let decision := Json.mkObj [("before", encode s.shape x), ("command", encode c.shape y),
    ("applied", toJson result.1), ("after", encode s.shape result.2.1),
    ("emissions", toJson (result.2.2.1.map (encodeValue e))), ("outcome", encodeValue o result.2.2.2)]

  match app.entity with
  | .external _ => decision
  | .declared _ refs =>
    let links := refs.map fun r =>
      let key := r.key result.2.1
      (r.field.directName.get r.valid.1, Json.mkObj [
        ("entity", .str r.target.id), ("revision", toJson r.target.revision),
        ("partition", .str key.partition), ("id", .str key.id)])
    decision.setObjVal! "references" (Json.mkObj links)

/-- Produce the standalone fixture using the underlying transition and state. -/
def fixture (app : SingleOperation s c e o) := app.toTransitionModel.fixture

/-- A named transition with its own command, emissions and result. The root
fixes the state layout. The operation can remain private to workflows. -/
structure Operation (root : Entity s) where
  /-- Unique application-wide symbol, independent of any route. -/
  id : String
  /-- Exact revision used by endpoint and workflow references. -/
  revision : Nat
  /-- Location of the authoring declaration for diagnostics. -/
  source : String
  /-- Input schema, empty for a command that takes only an entity key. -/
  command : Schema := Shape.nil
  /-- Record shape shared by all emissions. Empty by default. -/
  event : Shape := .nil
  /-- Closed domain vocabulary shared by guard failures and successful returns. -/
  outcome : EnumSchema
  /-- Pure decision on one snapshot. Neither guards nor results depend on HTTP. -/
  action : Transition s.shape command.shape (object event) (enumeration outcome)
  /-- Defaults and predicates evaluated before the first guard. -/
  input : InputContract command := {}

/-- Package a root and its typed operations without erasing their relationship.
All transitions see the same seeds, invariant and repository. -/
structure EntityModule where
  /-- Schema index of this module's root. -/
  schema : Schema
  /-- Entity owning the rows, partition and local ID selectors. -/
  root : Entity schema
  /-- Invariant checked for every seed and transition. -/
  invariant : Expr schema.shape .nil flag
  /-- Initial rows used only when opening a fresh repository. -/
  seeds : List (Record schema.shape) := []
  /-- Same-partition references used by decisions on this root. -/
  references : List (Reference root) := []
  /-- Independently addressable commands over the same rows. -/
  transitions : List (Operation root)
  /-- Named projections, including internal existence checks. -/
  queries : List (IR.PointRead root) := []
  /-- Optional server-generated identity initializers for this root. -/
  creates : List (IR.Create root) := []

/-- Finite control flow. Every key is selected from a text field of the
request. Each terminal is a member of this workflow's result enum. -/
inductive Workflow.Body (input : Shape) (result : EnumSchema) where
  /-- Finish with a declared result case. -/
  | done (outcome : Case result)
  /-- Only a point query can supply an existence test. -/
  | existsRow {s : Schema} {root : Entity s} (query : IR.PointRead root)
      (key : Path input text) (present absent : Body input result)
  /-- The operation fixes the command type. Rejection or absence takes the second edge.
  Earlier steps have already committed. A physical fault stops execution. -/
  | call {s : Schema} {root : Entity s} (op : Operation root) (key : Path input text)
      (command : Record op.command.shape) (applied rejected : Body input result)

/-- A workflow owns its public identity and contracts. Link it to an application
and its endpoints by passing this definition directly. -/
structure Workflow (input : Shape) (result : EnumSchema) where
  /-- Stable name in the common namespace of executable definitions. -/
  id : String
  /-- Positive version required by every reference to this definition. -/
  revision : Nat
  /-- The portable host currently accepts text keys and constant step commands. -/
  body : Workflow.Body input result

/-- One effect requested from a Lean interpreter. The key carries the exact
root and partition. The command stays typed all the way to the interpreter. -/
inductive Workflow.Step where
  /-- Test for a row in the supplied scope. -/
  | existsRow {s : Schema} {root : Entity s} (query : IR.PointRead root) (key : EntityKey root)
  /-- Evaluate and commit one command, returning whether it applied. -/
  | call {s : Schema} {root : Entity s} (op : Operation root) (key : EntityKey root)
      (command : Record op.command.shape)

/-- Execute against an explicit effect interpreter. `partition` comes from the
host binding. A failure in the supplied monad stops before either continuation. -/
def Workflow.run [Monad m] (w : Workflow input result) (partition : String)
    (request : Record input) (step : Step → m Bool) : m (Case result) :=
  go w.body
where
  go : Workflow.Body input result → m (Case result)
    | .done outcome => pure outcome
    | .existsRow q k yes no => do
      if ← step (.existsRow q ⟨partition, k.read request⟩) then go yes else go no
    | .call op k cmd yes no => do
      if ← step (.call op ⟨partition, k.read request⟩ cmd) then go yes else go no

/-- Keep each workflow's own indices when collecting heterogeneous definitions. -/
inductive Workflow.Packed where
  /-- Capture the request shape and result enum together with their body. -/
  | pack {input : Shape} {result : EnumSchema} (definition : Workflow input result)

instance : CoeOut (Workflow input result) Workflow.Packed := ⟨.pack⟩

/-- A POST can create a row, decide a command or start a workflow. -/
inductive Mutation where
  /-- Initialize a fresh identity under the application scope. -/
  | create {s : Schema} {root : Entity s} (definition : IR.Create root)
  /-- Invoke a single transition on the selected root. -/
  | command {s : Schema} {root : Entity s} (definition : Operation root)
  /-- Execute an entire finite workflow. -/
  | workflow (definition : Workflow.Packed)

instance : CoeOut (IR.Create root) Mutation := ⟨.create⟩
instance : CoeOut (Operation root) Mutation := ⟨.command⟩
instance : CoeOut (Workflow input result) Mutation := ⟨fun w => .workflow (.pack w)⟩

/-- A protocol binding stores a definition, never a caller-supplied ID pair. -/
inductive Handler where
  /-- Project a single row. -/
  | query {s : Schema} {root : Entity s} (definition : IR.PointRead root)
  /-- Execute a creation, command or workflow. -/
  | mutation (definition : Mutation)

instance : CoeOut (IR.PointRead root) Handler := ⟨.query⟩
instance : Coe Mutation Handler := ⟨.mutation⟩

/-- Only HTTP command routes map cases. Queries, creates and workflows use
the adapter's fixed response conventions. -/
abbrev Handler.Responses : Handler → Type
  | .mutation (.command op) => ClosedResponses op.outcome
  | _ => Unit

/-- Explicitly expose a typed definition through one protocol. -/
inductive Endpoint where
  /-- HTTP derives the method from the definition. Prefer the checked get/post helpers. -/
  | http (name path : String) (handler : Handler) (responses : handler.Responses)
  /-- Standard input/output method name and the definition to execute. -/
  | jsonLines (method : String) (handler : Handler)

/-- Bind a named HTTP GET. Only a point read can supply the result. -/
def Endpoint.get (name path : String) (q : IR.PointRead root) : Endpoint :=
  .http name path (.query q) ()

/-- Bind a named HTTP POST. A command requires an exhaustive response table
for its exact enum. Creates and workflows take no extra argument. -/
def Endpoint.post (name path : String) (action : Mutation)
    (responses : (Handler.mutation action).Responses := by
      first | exact () | fail "a command POST requires respond { case => status, ... }") : Endpoint :=
  .http name path (.mutation action) responses

/-- One revision of a linked application. Entity state is scoped to this
application. Only explicitly bound operations are externally reachable. -/
structure Application where
  /-- Stable application identity, retained across compatible publication. -/
  id : String
  /-- Positive semantic revision, distinct from the digest of the artifact. -/
  revision : Nat
  /-- Trusted local partition shared by all endpoints and workflow steps. -/
  partition : String
  /-- Minimum guarantee required for each individual commit. -/
  repository : Repository
  /-- Each root is declared once. -/
  entities : List EntityModule
  /-- Named control-flow trees over the operation catalog. -/
  workflows : List Workflow.Packed := []
  /-- Protocol projections. Several endpoints may bind the same target. -/
  endpoints : List Endpoint
  /-- Reject keys the local adapter cannot address. -/
  partitionValid : Get.validPartition partition = true := by decide

end Cohesive.Portable
