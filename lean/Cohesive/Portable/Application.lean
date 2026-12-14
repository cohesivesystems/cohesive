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

/-- One portable operation over state schema `s` and command schema `c`.
The current exporter accepts a flat record event with an enum outcome, or text for both.
A typed declaration can still use features outside the Rust subset. Run `cohesive verify`
to check lowering, solver obligations and plan admission. -/
structure Application (s c : Schema) (event outcome : Contract := text) where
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
  /-- Bind the command to an HTTP route and map its outcomes to response statuses. -/
  post : Post outcome
  /-- Minimum isolation and recovery guarantees required from the selected adapter. -/
  repository : Repository
  /-- Initial rows for a fresh host. Publishing a compatible revision retains the current rows. -/
  seeds : List entity.Seed
  /-- Defaults and command rules applied before the transition. Schema refinements also apply. -/
  input : InputContract c := {}
  /-- Optional projection over the same root. A read reserves no stock and locks no future write. -/
  get : Option entity.Get := none
  /-- Opt in to server-generated IDs and projected command responses in the read scope. -/
  collection : Option (entity.Collection get) := none

/-- Both schema refinements and the application invariant must hold. -/
def Application.safe (app : Application s c e o) (x : Record s.shape) : Bool :=
  app.invariant.eval x () && (({} : InputContract s).violations x).isEmpty

/-- Search the finite tree of commands from a seed. Return the shortest prefix on
the first failing path. Rejected commands leave the snapshot unchanged, so their
suffixes are already covered by the remaining search at this node. -/
def Application.counterexample (app : Application s c e o) (commands : List (Record c.shape)) :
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
def fixture (app : Application s c e o) (x : Record s.shape) (y : Record c.shape) : Json :=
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

end Cohesive.Portable
