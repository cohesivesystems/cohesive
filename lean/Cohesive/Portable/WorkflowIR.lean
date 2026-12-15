import Cohesive.Model.Entity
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

/-- A field in the immutable invocation or in the current query row.
The reserved row prefix belongs to the transport. -/
inductive Field where
  /-- Direct request field, also visible inside a row action. -/
  | request (name : String)
  /-- Direct scalar column of a singleton or iterated result. -/
  | row (column : String)
  deriving BEq

/-- The pure, scalar fragment admitted for process choices. The index rules
out comparing unrelated operands or branching on a non-Boolean value. -/
inductive Test : Scalar → Type where
  /-- A constant under its exact scalar contract. -/
  | lit {k : Scalar} (value : k.Val) : Test k
  /-- A field resolved against the lexical scope during lowering. -/
  | field {k : Scalar} (path : Field) : Test k
  /-- Exact equality of two scalars of the same type. -/
  | eq {k : Scalar} (a b : Test k) : Test .flag
  /-- Inclusive integer comparison. -/
  | le (a b : Test .integer) : Test .flag
  /-- Short-circuit conjunction. -/
  | both (a b : Test .flag) : Test .flag
  /-- Evaluate only the selected Boolean alternative. -/
  | choose (p a b : Test .flag) : Test .flag

private def sameTest : {k : Scalar} → Test k → Test k → Bool
  | k, .lit a, .lit b => k.equal a b
  | _, .field a, .field b => a == b
  | _, .eq (k := k) a b, .eq (k := l) c d =>
    if h : l = k then sameTest a (h ▸ c) && sameTest b (h ▸ d) else false
  | _, .le a b, .le c d | _, .both a b, .both c d => sameTest a c && sameTest b d
  | _, .choose p a b, .choose q c d => sameTest p q && sameTest a c && sameTest b d
  | _, _, _ => false

instance : BEq (Test k) := ⟨sameTest⟩

mutual
  private def sameValue : (k : Contract) → Value k → Value k → Bool
    | .scalar k, a, b => k.equal a b
    | .object s, a, b => sameRecord s a b
    | .optional _, none, none => true
    | .optional s, some a, some b => sameRecord s a b
    | .optional _, _, _ => false
    | .collection s, a, b => List.isEqv a b (sameRecord s)

  private def sameRecord : (s : Shape) → Record s → Record s → Bool
    | .nil, _, _ => true
    | .field _ k rest, a, b => sameValue k a.1 b.1 && sameRecord rest a.2 b.2
end

/-- Payloads may copy a field or supply a typed constant, including enum
cases and collections. They cannot evaluate arbitrary code at dispatch. -/
inductive Argument where
  /-- Read from the invocation or current row. -/
  | input (field : Field)
  /-- Preserve the contract needed to interpret the literal. -/
  | lit (kind : Contract) (value : Value kind)

instance : BEq Argument where
  beq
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
  /-- Bind a complete ordered query result once. -/
  | fetch (name : String) (query : Ref) (args : Arguments) (next : Flow result)
  /-- Return the given case on an empty bag. -/
  | nonempty (name : String) (empty : Case result) (next : Flow result)
  /-- Enter singleton row scope or select the appropriate cardinality exit. -/
  | one (name : String) (empty multiple : Case result) (next : Flow result)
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
  /-- Branch on one operation's outcome. -/
  | perform (action : Task) (yes no : Flow result)
  /-- Select one successor by a pure predicate. -/
  | choice (test : Test .flag) (yes no : Flow result)
  /-- Match an exact text value with explicit fallback. -/
  | matchText (field : Field) (pattern : String) (yes no : Flow result)
  /-- A structured fork and its reciprocal join. -/
  | fork (branches : List Branch) (limits : WorkLimits) (policy : JoinPolicy) (yes no : Flow result)
  /-- End the activation with an instruction and its named outgoing edges. -/
  | effect (instruction : Effect)
  deriving BEq

/-- Semantics compared when linking a workflow reference. No authoring
closures, source locations, endpoint names or serialized nodes are retained. -/
structure Definition where
  /-- Ordered request shape with field refinements. -/
  input : Schema
  /-- Exact enum including semantic case IDs and wire tokens. -/
  result : EnumSchema
  /-- Control flow on the first activation. -/
  entry : Flow result
  /-- Named resumption blocks in canonical label order. -/
  continuations : List (String × Flow result)
  /-- Policy for interrupted activations. -/
  recovery : Recovery
  /-- Optional cancellation cleanup. -/
  finalizer : Option Child

-- All refinement selectors in an admitted workflow are direct fields.
private def constraints (s : Schema) :=
  s.fields.map fun field => (field.path.directName, field.spec)

instance : BEq Definition where
  beq a b :=
    a.input.shape == b.input.shape && constraints a.input == constraints b.input &&
    a.recovery == b.recovery && a.finalizer == b.finalizer &&
    if h : b.result = a.result then
      a.entry == (h ▸ b.entry) && a.continuations == (h ▸ b.continuations)
    else false

/-- A linked definition with the exact catalog identity and diagnostic provenance. -/
structure Document where
  /-- Public workflow ID and revision. -/
  target : Ref
  /-- Declaration location emitted with the artifact. -/
  source : String
  /-- Semantic payload shared by all interpretations. -/
  definition : Definition

end IR.Process
end Cohesive.Portable
