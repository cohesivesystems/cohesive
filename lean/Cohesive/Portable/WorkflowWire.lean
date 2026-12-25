import Cohesive.Portable.WorkflowIR
import Cohesive.Portable.TransitionWire

/-!
# Workflow wire layout

The linker owns lexical scope and typed outcomes. This projection keeps
the legacy positional payloads, token spelling and argument objects.
Policy and effect declarations already have the right wire shape in
`IR.Process`. Both writers and readers use those declarations directly.
-/

namespace Cohesive.Portable.Wire.Program
open IR.Process

/-- One call operand. Literal data can include collections and is decoded
against the exact callee schema. Only the payload itself is open JSON. -/
inductive Arg where
  /-- Copy a request or row field. -/
  | input : String → Arg
  /-- Read a continuation output. -/
  | bound : ValuePath → Arg
  /-- Entity paths start with a binding name. Command paths select input. -/
  | computed : Expr BoundOperand → Arg
  /-- Value encoded by the declared contract. -/
  | lit : Lean.Json → Arg
  deriving Lean.ToJson

/-- Named arguments form one object keyed by the callee's field names. -/
structure Arguments where
  /-- Unique names checked by the linker. -/
  fields : List (String × Arg)

instance : Lean.ToJson Arguments := ⟨fun args =>
  Lean.Json.mkObj (args.fields.map fun (key, arg) => (key, Lean.toJson arg))⟩

/-- Exact targets and their projected operands. -/
inductive Task where
  /-- Read older pinned inline captures. New workflows emit performInto. -/
  | capture : String → String → Task → Task
  /-- Query existence. -/
  | someRows : IR.Ref → Arguments → Task
  /-- Point read and optional retry demand. -/
  | evaluateRelation : IR.Ref → String → Option ReadPolicy → Task
  /-- Addressed command invocation. -/
  | invokeTransition : IR.Ref → String → Arguments → Task
  deriving Lean.ToJson

/-- A sequence of tasks sharing one branch identity. -/
structure Branch where
  /-- Stable sibling ID. -/
  id : String
  /-- Optional capacity domain. -/
  capacity : Option String
  /-- Execution order within this branch. -/
  tasks : List Task
  deriving Lean.ToJson

/-- Structured join with two lexical continuations. -/
structure Join (Next : Type) where
  /-- Explicit threshold and failure handling. -/
  policy : JoinPolicy
  /-- Threshold reached. -/
  yes : Next
  /-- Threshold missed. -/
  no : Next
  deriving Lean.ToJson

/-- One layer of structured control flow. Lean encodes children bottom up.
Rust ties the recursive edges to the same node type and also admits selected
named effects at activation boundaries. -/
inductive Flow (Next : Type) where
  /-- Forward isolation and body, correction isolation and body, remaining program. -/
  | saga : IR.Isolation → Next → IR.Isolation → Next → Next → Flow Next
  /-- Isolation, lexical body and successor after commit. -/
  | atomic : IR.Isolation → Next → Next → Flow Next
  /-- Declared abort token and post-rollback terminal program. -/
  | rollback : String → Next → Flow Next
  /-- Capture ordered rows under a lexical name. -/
  | fetch : String → IR.Ref → Arguments → Next → Flow Next
  /-- Empty result exit and remaining program. -/
  | nonempty : String → String → Next → Flow Next
  /-- Empty and multiple exits followed by singleton scope. -/
  | one : String → String → String → Next → Flow Next
  /-- Explicit empty and multiple programs run with the original request.
  Only the last program receives a row. -/
  | matchOne : String → Next → Next → Next → Flow Next
  /-- Iteration policy, row action and outer continuation. -/
  | forEach : String → Workflow.Iteration String → Next → Next → Flow Next
  /-- Child target and arguments, accepted child token and rejected parent token. -/
  | invokeProcess : IR.Ref → Arguments → String → String → Flow Next
  /-- Return from the current row. -/
  | advance
  /-- Successful terminal token. -/
  | «return» : String → Flow Next
  /-- Authored failure token. -/
  | fail : String → Flow Next
  /-- Stage a reply for the conversation that admitted this workflow. -/
  | sendExchange : ExchangePort → Arguments → Continuation → Flow Next
  /-- Send and register a typed reply in one journal step. -/
  | protocolTurn : ExchangePort → Arguments → Continuation → ExchangePort → String → Flow Next
  /-- Project a present result onto the success edge or exit on absence. -/
  | performInto : Task → Option String → Continuation → String → Flow Next
  /-- Branch on the operation decision. -/
  | perform : Task → Next → Next → Flow Next
  /-- Branch on the shared scalar expression language. -/
  | boundChoice : Expr BoundOperand → Next → Next → Flow Next
  /-- Immutable request condition. -/
  | choice : Expr String → Next → Next → Flow Next
  /-- Exact text comparison with fallback. -/
  | «match» : String → String → Next → Next → Flow Next
  /-- Labeled branches. Keep the inline task fork discriminator unambiguous. -/
  | scheduledFork (branches : List ScheduledBranch) (limits : WorkLimits) (join : String)
  /-- Independent branches and their reciprocal join. -/
  | fork (branches : List Branch) (limits : WorkLimits) (join : Join Next)
  deriving Lean.ToJson

/-- A workflow definition travels alongside its exact catalog target.
The block representation depends on the selected interpreter. -/
structure Process (Block : Type) where
  /-- Source location for admission errors. -/
  source : String
  /-- Ordered input fields. -/
  input : Layout
  /-- Absent on unrefined inputs. -/
  refinements? : Option Refinements
  /-- Result tokens in declaration order. -/
  outcomes : List String
  /-- First activation. -/
  entry : Block
  /-- Blocks in canonical label order. -/
  continuations : List (String × Block)
  /-- Absence preserves independent step publication. -/
  atomicIsolation? : Option IR.Isolation
  /-- Omitted when host-local admission is permitted. -/
  durability? : Option WorkflowDurability
  /-- Required restart behavior. -/
  recovery : Recovery
  /-- Optional cleanup effect. -/
  finalizer : Option Effect
  /-- Absent on the original keyed correction protocol. -/
  finalizerTimeoutMs? : Option Nat
  deriving Lean.ToJson

end Cohesive.Portable.Wire.Program
