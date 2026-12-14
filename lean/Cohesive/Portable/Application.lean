import Cohesive.Portable.IR
import Cohesive.Model.Json
import Cohesive.Transitions.Transition

namespace Cohesive.Portable
open Lean (Json toJson)

/-- Single-key isolation. A rejection leaves the stored record unchanged.
An applied decision publishes the entire candidate before returning ordered emissions.
Durability additionally requires recovery of the decision across host failure. -/
inductive Repository where
  | atomicEntity
  | durableAtomicEntity

/-- One HTTP code per case in declaration order. Changing the enum invalidates stale tables. -/
structure ClosedResponses (e : EnumSchema) where
  entries : List (Case e × Nat)
  exhaustive : entries.map (·.1.id) = e.cases.map Prod.fst

/-- Text responses are retained for the earlier portable formats. -/
abbrev Responses : Contract → Type
  | .scalar .text => List (String × Nat)
  | .scalar (.enumeration e) => ClosedResponses e
  | _ => Empty

/-- The path contains one {id}, preceded by {partition} for explicit entities. The JSON request body is the entire command. -/
structure Post (o : Contract := text) where
  path : String
  responses : Responses o

/-- Legacy examples use external keys. Explicit entities derive keys from their rows. -/
inductive Binding (s : Schema) where
  | external (id : String)
  | declared (root : Entity s) (references : List (Reference root) := [])

instance : Coe String (Binding s) := ⟨.external⟩

def Binding.id : Binding s → String
  | .external name => name
  | .declared e _ => e.id

abbrev Binding.Seed : Binding s → Type
  | .external _ => String × Record s.shape
  | .declared .. => Record s.shape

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
  query : IR.PointRead root
  partition : String
  path : String
  partitionValid : Get.validPartition partition = true := by decide
  pathValid : Get.validPath path = true := by decide

/-- Resolve the trusted partition from the binding and accept only a local ID. -/
def Get.eval {root : Entity s} (binding : Get root) (rows : List (Record s.shape))
    (id : String) : Option (Record binding.query.result) :=
  binding.query.eval rows ⟨binding.partition, id⟩

abbrev Binding.Get : Binding s → Type
  | .external _ => Empty
  | .declared root _ => Portable.Get root

/-- A state property cannot depend on the current command. -/
structure Application (s c : Schema) (event outcome : Contract := text) where
  entity : Binding s
  operation : String
  source : String
  action : Transition s.shape c.shape event outcome
  invariant : Expr s.shape .nil flag
  post : Post outcome
  repository : Repository
  seeds : List entity.Seed
  input : InputContract c := {}
  get : Option entity.Get := none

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

/-- Replay against the same typed interpreter used by proofs and the SMT checker. -/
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
