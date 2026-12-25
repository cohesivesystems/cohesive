import Cohesive.Portable.Interaction
import Cohesive.Portable.Definitions

/-!
# Typed interfaces for static composition

A computation owns input and output ports. A contract vertex can connect
multiple computations without representing an executable step of its own.
Payload equality is local to one linked catalog. Runtime validation, delivery
and settlement remain separate obligations.
-/
namespace Cohesive.Portable.InteractionGraph
open IR

/-- Keep the catalog namespace even where two roles share an exact reference.
An await clause may name an incoming contract without specifying its family.
Anonymous outputs are private to a producer and cannot satisfy a named subscription. -/
inductive Node where
  /-- A local catalog symbol or a required operation in the indicated namespace. -/
  | definition (kind : DefinitionKind) (target : Ref)
  /-- Externally keyed entity with no declared revision. -/
  | external (name : String)
  /-- Request protocol shared by the caller and its outcome routes. -/
  | request (contract : Ref)
  /-- Explicit reply contract used to discharge a process obligation. -/
  | reply (contract : Ref)
  /-- Directed notification with no response obligation. -/
  | signal (contract : Ref)
  /-- Interaction awaited by contract, with no inferred producer or family. -/
  | incoming (contract : Ref)
  /-- Unaddressable text or record emission scoped to its transition. -/
  | anonymous (producer : Ref)
  /-- A projection over committed before and after images. -/
  | changes (projection : Ref)
  /-- One independently maintained occurrence collection. -/
  | subscription (consumer : Ref)
  /-- Maintained projection, including a private migration candidate. -/
  | materialization (query : Ref)
  /-- The fused relational computation and invocation projection of one named flow. -/
  | transform (flow : Ref)
  /-- A stand-alone computation over typed data. -/
  | operator (target : Ref)
  deriving BEq, Lean.ToJson

/-- Look up the exact workflow selected by a typed declaration. -/
def Node.workflow (w : Workflow input result) : Node :=
  .definition .workflow ⟨w.id, w.revision⟩

/-- Look up a transition without repeating its identity or revision. -/
def Node.transition (op : Command root input events output) : Node :=
  .definition .transition ⟨op.id, op.revision⟩

/-- Look up a named publication by its contract, independently of the producer. -/
def Node.event (event : EventContract) : Node :=
  .definition .event ⟨event.id, event.revision⟩

/-- The logical occurrence boundary is independent of the consuming flow. -/
def Node.stream : Storage.Stream → Node
  | .published e _ => .event e
  | .changes c => .changes c.target
  | .updates u => .changes u.target

/-- Orientation relative to the owning computation. -/
inductive Direction where
  /-- Accept values. -/
  | input
  /-- Provide values. -/
  | output

/-- Equal record layouts do not identify a protocol or its direction. -/
inductive Boundary where
  /-- Structural data between pure operators. -/
  | value
  /-- Normalized arguments to one exact operation or request. -/
  | argument (target : Node)
  /-- Return value of an operation. -/
  | result (target : Node)
  /-- One observation of the named source. -/
  | snapshot (subject : Node)
  /-- One side of a committed update. Both images belong to the same update. -/
  | image (subject : Node) (side : Storage.ChangeImage)
  /-- One immutable stream element, independent of delivery identity. -/
  | occurrence (stream : Node)
  /-- Success payload before the response route builds its command. -/
  | success (request : Node)
  /-- Domain error before the failure route builds its command. -/
  | failure (request : Node)
  /-- One scheduled response case. -/
  | outcome (request : Node) (caseId : String)
  /-- Signal, incoming contract or directed reply. -/
  | message (contract : Node)
  deriving BEq, Lean.ToJson

-- Inspection expands enum and refinement identities in place. Unlike a wire
-- layout this also covers nullable scalars and has no external catalog.
open Lean (Json toJson) in
private def scalarJson : Scalar → Json
  | .flag => .str "flag"
  | .integer => .str "integer"
  | .text => .str "text"
  | .enumeration e => Json.mkObj [("enum", Wire.enumSchema e)]

mutual
  private def contractJson : Contract → Lean.Json
    | .scalar k => scalarJson k
    | .nullable k => .mkObj [("nullable", scalarJson k)]
    | .object s => .mkObj [("object", Lean.toJson (shapeJson s))]
    | .collection s => .mkObj [("collection", Lean.toJson (shapeJson s))]
    | .optional s => .mkObj [("optional", Lean.toJson (shapeJson s))]

  private def shapeJson : Shape → List (String × Lean.Json)
    | .nil => []
    | .field name k rest => (name, contractJson k) :: shapeJson rest
end

local instance : Lean.ToJson Contract := ⟨contractJson⟩
local instance : Lean.ToJson Constraint :=
  ⟨fun c => Lean.toJson (c.name, Wire.refinementJson c.spec)⟩

/-- A typed endpoint. Direction is checked by Lean even before resolving
external contracts. A missing payload is an open obligation, never a wildcard. -/
structure Port (direction : Direction) where
  /-- Protocol role with its nominal identity, or structural data. -/
  boundary : Boundary
  /-- Type of one value in this direction, when known. -/
  payload : Option Contract
  /-- Exact field refinements on a normalized record. -/
  constraints : List Constraint := []
  /-- Actual publisher on an output, optional required publisher on an input. -/
  producer : Option Node := none
  deriving BEq, Lean.ToJson

/-- A computation acts as a source at an output port. The computation
itself can also consume values through any of its inputs. -/
abbrev Source := Port .output

/-- A sink is an input of a computation, including its exact protocol
boundary, publisher restriction, payload and refinements. -/
abbrev Sink := Port .input

/-- Why a direct handoff cannot be formed. -/
inductive Mismatch where
  /-- Different nominal targets or roles. -/
  | boundary
  /-- The subscription excludes this publisher. -/
  | producer
  /-- One or both ends still need a payload declaration. -/
  | unresolved
  /-- Different ordered layouts or scalar domains. -/
  | payload
  /-- Different field bindings, bounds or diagnostics. -/
  | constraints
  deriving BEq, Lean.ToJson

/-- Lean representation of one normalized value. An unknown contract has
no inhabitants until linked. Refinements are checked by the owning operation. -/
abbrev Port.Value (p : Port d) : Type :=
  match p.payload with
  | none => Empty
  | some k => Cohesive.Value k

/-- Check a direct output-to-input handoff and transport a typed value using
the checked equality. This reference interpretation supplies no delivery,
validation or authorization evidence. No function is stored in the graph. -/
def Port.connect (send : Source) (recv : Sink) :
    Except Mismatch (send.Value → recv.Value) := do
  unless send.boundary == recv.boundary do throw .boundary
  if recv.producer.isSome && send.producer != recv.producer then throw .producer
  if send.payload.isNone || recv.payload.isNone then throw .unresolved
  unless send.constraints == recv.constraints do throw .constraints
  if h : send.payload = recv.payload then
    return cast (by unfold Port.Value; rw [h])
  else throw .payload

/-- One logical computation interface. Repeated sites share a port. The
original definition still owns behavior, state and effects. -/
structure Computation where
  /-- Identity in this graph. -/
  node : Node
  /-- Values the computation accepts. -/
  inputs : Array Sink := #[]
  /-- Values it can provide. -/
  outputs : Array Source := #[]
  deriving BEq, Lean.ToJson

/-- Derive the interface of a pure expression directly from its indices.
This requires neither an entity nor a message protocol. -/
def Computation.expression (id : Ref) (_ : Expr s .nil k) : Computation :=
  { node := .operator id
    inputs := #[{ boundary := .value, payload := some (.object s) }]
    outputs := #[{ boundary := .value, payload := some k }] }

/-- A normalized invocation and its logical result, before any API encoding. -/
def Computation.operation (node : Node) (argument result : Contract)
    (inputs : List Constraint := []) (outputs : List Constraint := []) : Computation :=
  { node
    inputs := #[⟨.argument node, some argument, inputs, none⟩]
    outputs := #[⟨.result node, some result, outputs, none⟩] }

/-- An observation carries the same constraints as its owning entity. -/
def Port.snapshot (subject : Node) (schema : SchemaDefinition) : Port d :=
  ⟨.snapshot subject, some (.object schema.shape), schema.fields, none⟩

/-- Preserve the schema of each image, including field refinements. A source
named only by its reference still needs a linked row definition. -/
def Port.image (subject : Node) (side : Storage.ChangeImage) (schema : Option SchemaDefinition) :
    Port d :=
  ⟨.image subject side, schema.map (.object ·.shape), (schema.map (·.fields)).getD [], none⟩

end Cohesive.Portable.InteractionGraph
