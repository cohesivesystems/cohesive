import Cohesive.Portable.IR
import Cohesive.Portable.Process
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

/-- A named decision on one entity. The type fixes the full command schema
(including refinements), result vocabulary and optional emitted record shape.
The action is the same pure transition used by proofs and verification. -/
structure Transition (root : Entity s) (command : Schema) (outcome : EnumSchema)
    (event : Shape := .nil) where
  /-- Unique application-wide symbol, independent of any route. -/
  id : String
  /-- Exact revision used by endpoint and workflow references. -/
  revision : Nat
  /-- Location of the authoring declaration for diagnostics. -/
  source : String
  /-- Guards and writes observe the original row and normalized command. -/
  action : Cohesive.Transition s.shape command.shape (object event) (enumeration outcome)
  /-- Defaults and predicates evaluated before the first guard. -/
  input : InputContract command := {}

/-- A selector for one symbolic row in a two-input expression. The source
shape determines the available paths, even if the two rows share labels. -/
abbrev Transition.Binding (row state payload : Shape) :=
  ⦃k : Contract⦄ → Path row k → Expr state payload k

/-- Supply lexical selectors for the snapshot and command at elaboration.
Only the materialized decision survives in the portable definition. -/
def Transition.define {root : Entity s} {cmd : Schema} {result : EnumSchema} {event : Shape}
    (id : String) (revision : Nat) (source : String)
    (build : Binding s.shape s.shape cmd.shape → Binding cmd.shape s.shape cmd.shape →
      Cohesive.Transition s.shape cmd.shape (object event) (enumeration result)) :
    Transition root cmd result event :=
  { id, revision, source, action := build (fun ⦃_⦄ p => .left p) (fun ⦃_⦄ p => .right p) }

/-- Keep each command's indices when collecting transitions on a single root. -/
inductive Transition.Packed (root : Entity s) where
  /-- Store the original declaration with its exact input, result and event types. -/
  | pack {cmd : Schema} {result : EnumSchema} {event : Shape}
      (definition : Transition root cmd result event)

instance : CoeOut (Transition root cmd result event) (Transition.Packed root) := ⟨.pack⟩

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
  transitions : List (Transition.Packed root)
  /-- Named projections, including internal existence checks. -/
  queries : List (IR.PointRead root) := []
  /-- Optional server-generated identity initializers for this root. -/
  creates : List (IR.Create root) := []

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

/-- Register differently shaped queries without erasing their plans. -/
inductive CatalogQuery.Packed where
  /-- Preserve all three type indices until lowering. -/
  | pack {db : Catalog} {params result : Shape} (query : CatalogQuery db params result)

instance : CoeOut (CatalogQuery db params result) CatalogQuery.Packed := ⟨.pack⟩

/-- A read or command in a sequential or parallel branch. Keys are read
from the original request. Payload labels and types come from the operation. -/
inductive Workflow.Task (input : Shape) where
  /-- Observe a point query without reserving the row. -/
  | read {s : Schema} {root : Entity s} (query : IR.PointRead root)
      (key : Path input text) (policy : Option IR.Process.ReadPolicy := none)
  /-- Test the top-level bag for nonemptiness. Evaluation errors abort the step. -/
  | someRows {db : Catalog} {params result : Shape} (query : CatalogQuery db params result)
      (args : Expr input .nil (object params))
  /-- Apply one transition with a named argument expression. -/
  | invoke {s : Schema} {root : Entity s} {cmd : Schema} {result : EnumSchema} {event : Shape}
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

/-- Iteration over a bounded observation. A partition selector starts as a
typed row path. The wire representation keeps its direct field name. -/
inductive Workflow.Iteration (Key : Type) where
  /-- Stop immediately on a terminal result. Repeated writes are legal. -/
  | sequential
  /-- Every position is independent, including across batches. -/
  | parallel (limit : Nat)
  /-- Equal keys run in result order. Distinct keys must be independent. -/
  | partitioned (limit : Nat) (key : Key)
  deriving Lean.ToJson

/-- The wire limit must fit a positive unsigned 32-bit count on every target. -/
def Workflow.Iteration.checkLimit (n : Nat) : Except String Unit := do
  unless 0 < n && n < 2^32 do throw "parallel for limit must be in 1..4294967295"

/-- Resolve the selector once during linking. Only direct text columns
are schedulable in the local profile. -/
def Workflow.Iteration.lower : Iteration (Path row text) → Except String (Iteration String)
  | .sequential => pure .sequential
  | .parallel limit => do
    checkLimit limit
    return .parallel limit
  | .partitioned limit key => do
    checkLimit limit
    let some name := key.directName | throw "partition by requires a direct text column"
    return .partitioned limit name

/-- Structured control flow. Each fork owns exactly one reciprocal join.
External instructions resume through explicit labels in the same workflow. -/
inductive Workflow.Body : Shape → EnumSchema → Type where
  /-- Acquire the complete ordered bag once and retain it for the continuation. -/
  | fetch {db : Catalog} {params row : Shape} (name : String) (query : CatalogQuery db params row)
      (args : Expr input .nil (object params)) (next : Body input result) : Body input result
  /-- Check cardinality without evaluating a query or traversing its rows. -/
  | nonempty {db : Catalog} {params row : Shape} (name : String) (query : CatalogQuery db params row)
      (empty : Case result) (next : Body input result) : Body input result
  /-- Bind the only row for the remainder of the block. Both exceptions are explicit. -/
  | one {db : Catalog} {params row : Shape} (name : String) (query : CatalogQuery db params row)
      (empty multiple : Case result) (next : Body (Workflow.Focus input row) result) : Body input result
  /-- Visit each occurrence under the declared policy. Empty results skip to the next step. -/
  | forEach {db : Catalog} {params row : Shape} (name : String) (query : CatalogQuery db params row)
      (policy : Workflow.Iteration (Path row text)) (action : Body (Workflow.Focus input row) result)
      (next : Body input result) : Body input result
  /-- Invoke one exact child per keyed occurrence. Keep its body
  for reference execution and link-time equivalence, then emit only the
  target, input projection and typed terminal mapping. -/
  | invokeProcess {params : Shape} {out : EnumSchema} (target : IR.Process.Ref)
      (entry : Body params out) (labels : List String)
      (block : Fin labels.length → Body params out)
      (args : Expr input .nil (object params))
      (accepted : Case out) (rejected : Case result) (next : Body input result) : Body input result
  /-- Complete one iteration. Legal only in a row action. -/
  | advance : Body input result
  /-- Successful terminal outcome. -/
  | done (outcome : Case result) : Body input result
  /-- Authored failure is distinct from an adapter fault. -/
  | fail (outcome : Case result) : Body input result
  /-- Continue on success, otherwise follow the explicit absence or rejection edge. -/
  | perform (task : Workflow.Task input) (yes no : Body input result) : Body input result
  /-- A typed predicate over the immutable request. -/
  | choice (test : Expr input .nil flag) (yes no : Body input result) : Body input result
  /-- Exact text pattern with an explicit fallback. -/
  | matchText (key : Path input text) (pattern : String) (yes no : Body input result) : Body input result
  /-- Named branches, bounded dispatch and explicit threshold continuations. -/
  | parallel (branches : List (Workflow.Branch input)) (limits : IR.Process.WorkLimits)
      (join : IR.Process.JoinPolicy) (yes no : Body input result) : Body input result
  /-- A scheduler or adapter instruction with labeled outgoing edges. -/
  | effect (spec : IR.Process.Effect) : Body input result

/-- A workflow owns its public identity, request and result contracts.
Binding a definition does not make an unsupported capability executable. -/
structure Workflow (input : Shape) (result : EnumSchema) where
  /-- Stable name in the common namespace of executable definitions. -/
  id : String
  /-- Positive semantic revision. -/
  revision : Nat
  /-- First activation. -/
  body : Workflow.Body input result
  /-- Resumption bodies for external instructions and cancellation. -/
  continuations : List (String × Workflow.Body input result) := []
  /-- Requested behavior on interruption. -/
  recovery : IR.Process.Recovery := .ephemeral
  /-- Optional cancellation cleanup process. -/
  finalizer : Option IR.Process.Child := none
  /-- Source location captured by the workflow syntax. -/
  source : String := ""

/-- One effect requested from a Lean interpreter. -/
inductive Workflow.Step where
  /-- Test for a row in the supplied scope. -/
  | existsRow {s : Schema} {root : Entity s} (query : IR.PointRead root) (key : EntityKey root)
  /-- Evaluate and commit one typed command. -/
  | call {s : Schema} {root : Entity s} {cmd : Schema} {result : EnumSchema} {event : Shape}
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

-- Row-derived keys and payloads become available only after a complete read.
private def Workflow.checkBody {i : Shape} {result : EnumSchema} (request : Record i) (inParallelRow : Bool) :
    Workflow.Body i result → Except String (List Access)
  | .done _ | .fail _ | .advance => pure []
  | .fetch _ _ _ next | .nonempty _ _ _ next => checkBody request inParallelRow next
  | .forEach _ _ policy _ next => do
    discard policy.lower
    checkBody request inParallelRow next
  | .invokeProcess _ entry blocks _ args _ _ next => do
    unless blocks.isEmpty do throw "suspended child requires a scheduler"
    unless inParallelRow && (next matches .advance) do throw "expected a single partition child"
    checkBody (args.eval request ()) true entry
  | .one .. => pure [] -- The continuation is checked once its singleton is known.
  | .effect _ => throw "workflow requires a process adapter"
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
def Workflow.preflight (w : Workflow input result) (request : Record input) : Except String Unit := do
  unless w.recovery == .ephemeral && w.finalizer.isNone && w.continuations.isEmpty do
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
def Workflow.run [Monad m] [MonadExceptOf String m] (w : Workflow input result) (partition : String)
    (request : Record input) (step : Step → m Bool)
    (read : Reader m := fun _ _ _ => throwThe String "missing workflow query reader")
    (onKeyedBatch : String → Array Nat → m Unit := fun _ _ => pure ()) :
    m (Terminal result) := do
  ofExcept (w.preflight request)
  let some result ← go request {} w.body | throwThe String "advance outside iteration"
  return result
where
  perform {i : Shape} (x : Record i) : Task i → m Bool
    | .someRows q args => do return !(← read q partition (args.eval x ())).isEmpty
    | .read q k none => step (.existsRow q ⟨partition, k.read x⟩)
    | .read _ _ (some _) => throwThe String "read policy requires an adapter"
    | .invoke op k expr => step (.call op ⟨partition, k.read x⟩ (expr.eval x ()))
  -- Only the heterogeneous store erases row types. The linker verifies every
  -- consumer refers to the exact producer. Reusing a name never re-runs SQL.
  observation (bags : Std.TreeMap String (List Json)) (name : String) : m (List Json) := do
    let some data := bags[name]? | throwThe String s!"unbound query result '{name}'"
    return data
  go {i : Shape} {result : EnumSchema} (x : Record i) (bags : Std.TreeMap String (List Json)) :
      Body i result → m (Option (Terminal result))
    | .advance => pure none
    | .done value => pure (some ⟨value, false⟩)
    | .fail value => pure (some ⟨value, true⟩)
    | .fetch (row := row) name q args next => do
      let rows ← read q partition (args.eval x ())
      go x (bags.insert name (rows.map (encode row))) next
    | .nonempty name _ empty next => do
      let data ← observation bags name
      if data.isEmpty then return some ⟨empty, false⟩
      go x bags next
    | .one (row := row) name _ empty multiple next => do
      let data ← observation bags name
      match data with
      | [] => return some ⟨empty, false⟩
      | [item] =>
        let value ← ofExcept (decode row item)
        discard <| ofExcept (checkBody (value, x) false next)
        go (value, x) bags next
      | _ => return some ⟨multiple, false⟩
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
          let exit ← tryCatchThe String (Except.ok <$> go (value, x) bags action)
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
      go x bags next
    | .invokeProcess _ entry _ _ args accepted rejected next => do
      let some child ← go (args.eval x ()) {} entry | throwThe String "child did not terminate"
      if child.failed || child.outcome.wire != accepted.wire then return some ⟨rejected, false⟩
      go x bags next
    | .perform task yes no => do if ← perform x task then go x bags yes else go x bags no
    | .choice test yes no => if test.eval x () then go x bags yes else go x bags no
    | .matchText key pattern yes no => if key.read x == pattern then go x bags yes else go x bags no
    | .effect _ => throwThe String "workflow requires a process adapter"
    | .parallel branches _ join yes no => do
      let mut count := 0
      for b in branches.mergeSort (fun a b => a.id ≤ b.id) do
        if (← b.tasks.allM (perform x)) then count := count + 1
      if count >= join.mode.threshold branches.length then go x bags yes else go x bags no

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
  | command {s : Schema} {root : Entity s} {cmd : Schema} {result : EnumSchema} {event : Shape}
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

/-- Only HTTP command routes map cases. Queries, creates and workflows use
the adapter's fixed response conventions. -/
abbrev Handler.Responses : Handler → Type
  | .mutation (.command (result := result) _) => ClosedResponses result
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

/-- Bind a read-only POST with a JSON object of named query arguments. -/
def Endpoint.query (name path : String) (q : CatalogQuery db params result) : Endpoint :=
  .http name path (.catalog q) ()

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
  entities : List EntityModule := []
  /-- Parameterized read operations over independently deployed catalogs. -/
  queries : List CatalogQuery.Packed := []
  /-- Named control-flow trees over the operation catalog. -/
  workflows : List Workflow.Packed := []
  /-- Protocol projections. Several endpoints may bind the same target. -/
  endpoints : List Endpoint
  /-- Reject keys the local adapter cannot address. -/
  partitionValid : Get.validPartition partition = true := by decide

end Cohesive.Portable
