import Cohesive.Portable.Expression
import Cohesive.Portable.SchemaIR
import Cohesive.Portable.Process

/-!
# Portable process definitions

Like the C# ProcessDefinition, the payload owns contracts, control flow and
recovery. Calls name exact definitions. Source locations and the catalog key
live outside the payload. Structured blocks keep ordinary branches lexical,
and only transfers between activations need stable continuation labels.
-/

namespace Cohesive.Portable

/-- Iteration over a bounded observation. A partition selector starts as a
typed row path. The wire representation keeps its direct field name. -/
inductive Workflow.Iteration (Key : Type) where
  /-- Stop immediately on a terminal result. Repeated writes are legal. -/
  | sequential
  /-- Every position is independent, including across batches. -/
  | parallel (limit : Nat)
  /-- Equal keys run in result order. Distinct keys must be independent. -/
  | partitioned (limit : Nat) (key : Key)
  deriving Lean.ToJson, BEq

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

namespace IR.Process

/-- A workflow requires an exact message direction. The protocol owns
its delivery requirements and determines when the port is enabled. -/
structure ExchangePort where
  /-- Versioned message contract. -/
  target : Ref
  /-- Role originating the request or response. -/
  sender : Ref
  /-- Role receiving the request or response. -/
  receiver : Ref
  /-- Ordered scalar payload. -/
  fields : Wire.Layout
  deriving Lean.ToJson, BEq

/-- A field in the immutable invocation or in the current query row.
The reserved row prefix belongs to the transport. -/
inductive Field where
  /-- Direct request field, also visible inside a row action. -/
  | request (name : String)
  /-- Direct scalar column of a singleton or iterated result. -/
  | row (column : String)
  deriving BEq

/-- Workflow predicates share the portable scalar language. The local
workflow profile rejects arithmetic without overflow evidence at admission. -/
abbrev Test := Expression Field

/-- Payloads may copy a field or supply a typed constant, including enum
cases and collections. They cannot evaluate arbitrary code at dispatch. -/
inductive Argument where
  /-- Read from the invocation or current row. -/
  | input (field : Field)
  /-- Read a continuation output. -/
  | bound (path : ValuePath)
  /-- Evaluate a checked scalar expression in the incoming environment. -/
  | computed {k : Scalar} (expr : Expression BoundField k)
  /-- Preserve the contract needed to interpret the literal. -/
  | lit (kind : Contract) (value : Value kind)

instance : BEq Argument where
  beq
    | .computed (k := k) a, .computed (k := l) b => if h : l = k then a == (h ▸ b) else false
    | .bound a, .bound b => a == b
    | .input a, .input b => a == b
    | .lit k a, .lit l b => if h : l = k then sameValue k a (h ▸ b) else false
    | _, _ => false

/-- Named call arguments in the target's declaration order. -/
abbrev Arguments := List (String × Argument)

/-- A linked operation with success and absence or rejection outcomes. -/
inductive Task where
  /-- Test whether a catalog query returned any rows. -/
  | someRows (query : Ref) (args : Arguments)
  /-- Read a single entity with an optional retry policy. -/
  | evaluateRelation (query : Ref) (key : Field) (policy : Option ReadPolicy)
  /-- Apply one command at the selected key. -/
  | invokeTransition (command : Ref) (key : Field) (args : Arguments)
  deriving BEq

/-- One ordered sequence of tasks in an otherwise independent fork. -/
structure Branch where
  /-- Stable sibling identity used for canonical ordering. -/
  id : String
  /-- Optional capacity domain charged to this branch. -/
  capacity : Option String
  /-- Stop this branch at the first absence or rejection. -/
  tasks : List Task
  deriving BEq

/-- The child's success case retains its own enum even when the parent
has a case with the same spelling. -/
structure ChildCase where
  /-- Exact child result contract. -/
  schema : EnumSchema
  /-- The only child case that advances the parent. -/
  value : Case schema

instance : BEq ChildCase where
  beq a b := a.schema == b.schema && a.value.id == b.value.id

/-- One activation. The result schema indexes every authored terminal,
including failures, cardinality exits and child rejection mappings. -/
inductive Flow (result : EnumSchema) where
  /-- A committed forward block owns a correction until the remaining
  program succeeds. Both blocks have independently declared isolation. -/
  | saga (level : Isolation) (body : Flow result) (undoLevel : Isolation) (undo next : Flow result)
  /-- Commit the body's normal fallthrough before entering the successor. -/
  | atomic (isolation : Isolation) (body next : Flow result)
  /-- Roll back before entering the handler specialized to this declared reason. -/
  | rollback (reason : Case result) (handler : Flow result)
  /-- Bind a complete ordered query result once. -/
  | fetch (name : String) (query : Ref) (args : Arguments) (next : Flow result)
  /-- Return the given case on an empty bag. -/
  | nonempty (name : String) (empty : Case result) (next : Flow result)
  /-- Enter singleton row scope or select the appropriate cardinality exit. -/
  | one (name : String) (empty multiple next : Flow result)
  /-- Execute the action per occurrence and resume outside its row scope. -/
  | forEach (name : String) (policy : Workflow.Iteration String) (action next : Flow result)
  /-- One partition child. The accepted case ID belongs to the linked child.
  Success advances the iteration and any other exit selects the parent's case. -/
  | invokeProcess (child : Ref) (args : Arguments) (accepted : ChildCase) (rejected : Case result)
  /-- Finish a row action. -/
  | advance
  /-- Successful completion. -/
  | done (outcome : Case result)
  /-- Authored failure, distinct from a runtime fault. -/
  | fail (outcome : Case result)
  /-- Stage a message. When a reply port is present, bind its record on
  the success edge or finish with the supplied outcome on a missed turn. -/
  | sendExchange (port : ExchangePort) (args : Arguments) (next : Continuation)
      (reply : Option (ExchangePort × Case result))
  /-- Project a present result onto the success edge or exit on absence. -/
  | performInto (action : Task) (field : Option String) (next : Continuation) (missing : Case result)
  /-- Branch on the operation decision. -/
  | perform (action : Task) (yes no : Flow result)
  /-- Select one successor by a pure predicate. -/
  | boundChoice (test : Expression BoundField .flag) (yes no : Flow result)
  /-- Select by an immutable request predicate. -/
  | choice (test : Test .flag) (yes no : Flow result)
  /-- Match an exact text value with explicit fallback. -/
  | matchText (field : Field) (pattern : String) (yes no : Flow result)
  /-- A structured fork and its reciprocal join. -/
  | fork (branches : List Branch) (limits : WorkLimits) (policy : JoinPolicy) (yes no : Flow result)
  /-- End the activation with an instruction and its named outgoing edges. -/
  | effect (instruction : Effect)
  deriving BEq

/-- Plain returns use the original singleton instruction. A rollback or
recovery path requires a reader that can execute cardinality handlers. -/
def Flow.hasCardinalityHandlers : Flow result → Bool
  | .one _ (.done _) (.done _) _ => false
  | .one .. => true
  | .perform _ a b | .boundChoice _ a b | .choice _ a b | .matchText _ _ a b | .fork _ _ _ a b =>
    a.hasCardinalityHandlers || b.hasCardinalityHandlers
  | .fetch _ _ _ next | .nonempty _ _ next | .forEach _ _ _ next => next.hasCardinalityHandlers
  | _ => false

/-- Find lexical transactions in the serial profile, including handler paths. -/
def Flow.hasScopes : Flow result → Bool
  | .atomic .. | .saga .. => true
  | .perform _ a b | .boundChoice _ a b | .choice _ a b | .matchText _ _ a b => a.hasScopes || b.hasScopes
  | .rollback _ h => h.hasScopes
  | _ => false

/-- The compensation requirement includes all statically reachable branches. -/
def Flow.hasSaga : Flow result → Bool
  | .saga .. => true
  | .atomic _ a b | .perform _ a b | .boundChoice _ a b | .choice _ a b | .matchText _ _ a b =>
    a.hasSaga || b.hasSaga
  | .rollback _ h => h.hasSaga
  | _ => false

/-- Semantics compared when linking a workflow reference. No authoring
closures, source locations, endpoint names or serialized nodes are retained. -/
structure Definition where
  /-- Ordered request shape with field refinements. -/
  input : SchemaDefinition
  /-- Exact enum including semantic case IDs and wire tokens. -/
  result : EnumSchema
  /-- Control flow on the first activation. -/
  entry : Flow result
  /-- Named resumption blocks in canonical label order. -/
  continuations : List (String × Flow result)
  /-- Optional transaction spanning every participating read and command. -/
  atomicIsolation : Option Isolation
  /-- Admission and result retention, separate from the policy for individual attempts. -/
  durability : WorkflowDurability
  /-- Policy for interrupted activations. -/
  recovery : Recovery
  /-- Optional cancellation cleanup. -/
  finalizer : Option Child
  /-- Bound for the external cancellation request. -/
  finalizerTimeoutMs : Option Nat

instance : BEq Definition where
  beq a b :=
    a.input == b.input && a.atomicIsolation == b.atomicIsolation &&
    a.durability == b.durability && a.recovery == b.recovery && a.finalizer == b.finalizer &&
    a.finalizerTimeoutMs == b.finalizerTimeoutMs &&
    if h : b.result = a.result then
      a.entry == (h ▸ b.entry) && a.continuations == (h ▸ b.continuations)
    else false

/-- A linked process with exact catalog identity and diagnostic provenance. -/
abbrev Document := IR.Document Definition

end IR.Process
end Cohesive.Portable
