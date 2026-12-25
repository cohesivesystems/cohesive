import Cohesive.Portable.Requirements
import Cohesive.Portable.ApplicationIR
import Cohesive.Portable.OperationWire

/-!
# Portable application envelopes

Linking resolves the operation kind and exact revision. The existing
transport sends a reference and retains HTTP presentation on the binding.
Nested documents are parameters so a reader can preserve their original
bytes until the appropriate interpreter admits them.
-/
namespace Cohesive.Portable.Wire

local instance : Lean.ToJson IR.Application.Status := ⟨fun s => Lean.toJson (s.outcome, s.code)⟩

/-- A command or read can be exposed by several bindings. Positional
operands keep the original wire tags, order and required decision slot. -/
inductive Endpoint where
  /-- Route name, path, target and ordered command responses. -/
  | http : String → String → IR.Ref → List IR.Application.Status → Endpoint
  /-- The final operand is null for a full decision or an exact point read. -/
  | decision : String → String → IR.Ref → List IR.Application.Status → Option IR.Ref → Endpoint
  /-- Exact command, ordered statuses, success read, request and rejection policy. -/
  | action : String → String → IR.Ref → List IR.Application.Status → IR.Ref →
      IR.Application.RequestBody → ErrorBody → Endpoint
  /-- GET of a bounded single-root catalog projection. -/
  | view : String → String → IR.Ref → IR.Application.ViewPolicy → Endpoint
  /-- Keyed transaction, workflow outcome table and final singleton query. -/
  | transaction : String → IR.Application.Method → String → IR.Ref →
      List IR.Application.Status → IR.Ref → Endpoint
  /-- One POST and its exclusive GET projection share a workflow target. -/
  | admission : String → String → IR.Ref → IR.Application.AdmissionPolicy → Endpoint
  /-- Line-oriented method with no HTTP response policy. -/
  | jsonLines : String → IR.Ref → Endpoint
  deriving Lean.ToJson

/-- A single state owner with its operations in declaration order. -/
structure ModuleSpec where
  /-- Command-independent row contract. -/
  state : SharedState
  /-- Verified commands, including private workflow steps. -/
  transitions : Array OperationSpec
  /-- Point projections over this root. -/
  queries : List Read
  /-- Exact creation targets and initial rows. -/
  creates : List (IR.Ref × RowValue)
  /-- Omission selects optimistic concurrency and preserves the default wire format. -/
  concurrency? : Option Concurrency
  deriving Lean.ToJson

/-- The shared logical catalog. Q is the query document and W is the body
of a process. Only explicit endpoints make operations public. -/
structure ApplicationSpec (Q W : Type) where
  /-- Exact application identity. -/
  application : IR.Ref
  /-- Trusted invocation partition. -/
  partition : String
  /-- Root contracts and operations. -/
  entities : Array ModuleSpec
  /-- Legacy applications may omit the entire query catalog. -/
  queries? : Option (Array Q)
  /-- Workflow targets and their bodies. -/
  workflows : Array (IR.Ref × W)
  /-- Public bindings in declaration order. -/
  endpoints : Array Endpoint
  /-- Independent application interface, omitted by legacy producers. -/
  service? : Option IR.Application.ServiceDefinition := none
  deriving Lean.ToJson

/-- Verified publication input to the framing driver. M is the application
catalog. The driver fingerprints the exact bytes supplied by the producer. -/
structure ApplicationPayload (M : Type) where
  /-- Ordered capabilities of the linked application. -/
  «requires» : List IR.Capability
  /-- Full workflow result enums, including IDs and wire tokens. -/
  results : Array (IR.Ref × EnumSchema)
  /-- Same definition as the original unframed profile. -/
  model : M
  deriving Lean.ToJson

end Cohesive.Portable.Wire
