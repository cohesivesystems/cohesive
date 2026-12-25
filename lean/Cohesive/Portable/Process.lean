import Cohesive.Portable.TransitionWire

/-!
# Process policies and adapter instructions

The structured SDK and labeled continuations lower to the same process graph.
These are the semantic families of Cohesive.Processes IR v2. The Lean transport
uses local positive revisions and JSON, not the .NET execution document codec.
Contracts reference the application's catalog. No host callbacks, clocks or
credentials are captured here. A host must reject unsupported capabilities.
-/
namespace Cohesive.Portable.IR.Process

/-- Process references use the same exact identities as other portable definitions. -/
abbrev Ref := IR.Ref

/-- A named value produced by a continuation, with its declared schema. -/
structure Binding where
  /-- Identifier in the process environment. -/
  name : String
  /-- Versioned result contract. -/
  schema : Ref
  deriving Lean.ToJson, BEq

/-- A reference into the input, a recorded receipt, or another explicit binding. -/
structure ValuePath where
  /-- Binding to read. The initial input is named `input`. -/
  binding : String := "input"
  /-- Ordered field names. Empty selects the entire binding. -/
  fields : List String := []
  deriving Lean.ToJson, BEq

/-- A named control transfer with an optional produced binding. -/
structure Continuation where
  /-- Resume at this labeled node. -/
  target : String
  /-- Introduce a value on this edge only. -/
  output : Option Binding := none
  deriving Lean.ToJson, BEq

/-- Logical bounds on group work, distinct from local worker availability. -/
structure WorkLimits where
  /-- Upper bound on total branch or partition count. -/
  maximumItems : Nat
  /-- Bound on fresh starts in a single activation. -/
  maximumStartsPerActivation : Nat
  /-- Upper bound on concurrently active members. -/
  maximumParallelism : Nat
  /-- Required concurrency capacity. One permits serial interpretation. -/
  minimumParallelism : Nat := 1
  /-- Additional resource-specific bounds. -/
  capacityDomains : List (String × Nat) := []
  deriving Lean.ToJson, BEq

/-- A subscription either takes ownership of the exit or runs alongside the body. -/
inductive HandlerMode where
  /-- A winning subscription closes sibling work before its continuation runs. -/
  | interrupting
  /-- Additional work runs alongside the body and cannot win the scope. -/
  | nonInterrupting
  deriving Lean.ToJson, BEq

/-- A threshold of eligible branch completions. -/
inductive JoinMode where
  /-- All branches. -/
  | all
  /-- One branch. -/
  | any
  /-- An explicit positive quorum. -/
  | requiredCount (count : Nat)
  /-- Only the body or a winning interrupt may resolve this scheduled join. -/
  | eventScope (handlers : List (String × HandlerMode))
  deriving Lean.ToJson, BEq

/-- How failures affect the decision. -/
inductive JoinFailure where
  /-- Stop the group on the first failure. -/
  | failFast
  /-- Wait for enough eligible results and retain failures. -/
  | waitForRequired
  /-- Only successful results count. -/
  | excludeFailed
  deriving Lean.ToJson, BEq

/-- Disposition of work still running when the threshold is satisfied. -/
inductive Remaining where
  /-- Request cooperative cancellation. -/
  | cancelRemaining
  /-- Observe quiescence before advancing. -/
  | awaitRemaining
  /-- Allow independent work after advancing. -/
  | continueRemaining
  deriving Lean.ToJson, BEq

/-- Observable completion order and stable tie-breaking. -/
inductive Arbitration where
  /-- Ignore completion order and sort by stable identity. -/
  | branchIdentity
  /-- Retain completion sequence but arbitrate by identity. -/
  | observableBranchIdentity
  /-- Order by recorded sequence, then by identity. -/
  | completionThenBranchIdentity
  deriving Lean.ToJson, BEq

/-- Projection of winning branches for an any or required-count join. -/
structure Winners where
  /-- Recipient of the selected results. -/
  output : Binding
  /-- One result selector per named branch. -/
  branches : List (String × ValuePath)
  deriving Lean.ToJson, BEq

/-- Explicit join semantics. The default waits for every independent branch. -/
structure JoinPolicy where
  /-- Minimum eligible completion set. -/
  mode : JoinMode := .all
  /-- Failure arbitration. -/
  failure : JoinFailure := .excludeFailed
  /-- Fate of work outside the winning set. -/
  cancellation : Remaining := .awaitRemaining
  /-- Logical ordering and tie-break. -/
  order : Arbitration := .branchIdentity
  /-- Optional selection of binding values. -/
  winners : Option Winners := none
  /-- Explicit recovery edge when the group is cancelled. -/
  onCancellation : Option Continuation := none
  deriving Lean.ToJson, BEq

/-- Interpret the completion threshold independently of physical scheduling. -/
def JoinMode.threshold (total : Nat) : JoinMode → Nat
  | .all => total
  | .any | .eventScope _ => 1
  | .requiredCount n => n

/-- Read attempts cover the entire cooperative deadline. Only explicitly
classified adapter failures can cause another attempt. -/
structure ReadPolicy where
  /-- Total deadline in milliseconds, including backoff. -/
  timeoutMs : Option Nat := none
  /-- Maximum logical attempts, including the initial observation. -/
  maxAttempts : Nat := 1
  /-- Delay between retries, in milliseconds. -/
  retryDelayMs : Nat := 0
  /-- Stable failure codes eligible for retry. -/
  retryableFailureCodes : List String := []
  /-- Require recorded attempts and deadline recovery across restarts. -/
  durableProgress : Bool := false
  deriving Lean.ToJson, BEq

/-- Why a compensating request corrects a confirmed receipt. -/
inductive Trigger where
  /-- A later request was refused. -/
  | refusal
  /-- The process failed. -/
  | failure
  /-- Authored withdrawal. -/
  | explicit
  /-- The scope was cancelled. -/
  | cancellation
  deriving Lean.ToJson, BEq

/-- Forward effect or correction of a prior commitment in a named scope. -/
structure Compensation where
  /-- Owning recovery scope. -/
  scope : String
  /-- Optional nested scope. -/
  nestedScope : Option String := none
  /-- Original request node and trigger for a correction. -/
  corrects : Option (String × Trigger) := none
  deriving Lean.ToJson, BEq

/-- Required record levels including the root. -/
def replyDepth := 8
/-- Total rows across all collections in a single reply. -/
def replyRows := 64
/-- Maximum compact JSON payload in bytes, excluding the receipt. -/
def replyBytes := 65536

/-- Contract-owned terminal outcome and the selected continuation. -/
structure Outcome where
  /-- Semantic outcome case. -/
  caseId : String
  /-- Normal continuation. -/
  next : Continuation
  /-- Record returned on acceptance, under the pinned request contract. -/
  reply? : Option Wire.Layout := none
  /-- Compensation or reconciliation during cancellation. -/
  onCancellation : Option Continuation := none
  deriving Lean.ToJson, BEq

/-- What to do with a late, stale or duplicate input. -/
inductive Disposition where
  /-- Return a rejection. -/
  | reject
  /-- Record an observation. -/
  | observe
  /-- Recover the previously recorded disposition. -/
  | reusePriorDisposition
  deriving Lean.ToJson, BEq

/-- No matching process was found. -/
inductive MissingTarget where
  /-- Reject the incoming delivery. -/
  | reject
  /-- Record without advancing a process. -/
  | observe
  /-- Move the delivery to a dead letter destination. -/
  | deadLetter
  deriving Lean.ToJson, BEq

/-- Maximum alternatives in one activation. -/
def maxAwaitClauses := 16
/-- Maximum distinct deliveries retained per registration. -/
def maxAwaitDeliveries := 64

/-- A terminal response contract declared by a particular inbound request. -/
structure Response where
  /-- Versioned reply identity. -/
  contract : Ref
  /-- Terminal case discharged by this reply. -/
  outcome : String
  /-- Ordered wire fields of the response. -/
  payload : Wire.Layout
  deriving Lean.ToJson, BEq

/-- Lifecycle role of a child process. -/
inductive Purpose where
  /-- Ordinary child. -/
  | work
  /-- Undo confirmed work. -/
  | compensation
  /-- Resolve an ambiguous result. -/
  | reconciliation
  deriving Lean.ToJson, BEq

/-- Maximum wall-clock budget for a serial cancellation finalizer, including retries. -/
def maxFinalizerMs : Nat := 86400000

/-- Ownership of cancellation at a child boundary. -/
inductive Ownership where
  /-- Send cancellation to the child. -/
  | propagate
  /-- Child proceeds independently. -/
  | detach
  deriving Lean.ToJson, BEq

/-- Exact child declaration and its terminal request protocol. -/
structure Child where
  /-- Process to invoke. -/
  process : Ref
  /-- Request contract mapping its terminal results. -/
  contract : Ref
  /-- Contract cases for returned and failed results. -/
  returned : String
  /-- Contract case for authored failure. -/
  failed : String
  /-- Cancellation propagation. -/
  cancellation : Ownership := .propagate
  deriving Lean.ToJson, BEq

/-- Exact request outcome for each terminal state of a child attempt. -/
structure ChildMapping where
  /-- Normal completion, including ordinary business decisions. -/
  completed : String
  /-- Unhandled child failure. -/
  failed : String
  /-- Cooperative cancellation. -/
  cancelled : String
  /-- Forced termination after the invocation deadline. -/
  terminated : String
  deriving Lean.ToJson, BEq

/-- Handling of failed partition children. -/
inductive PartitionFailure where
  /-- Stop starting more work. -/
  | failFast
  /-- Observe all outcomes. -/
  | awaitAll
  deriving Lean.ToJson, BEq

/-- Explicitly bound work over a collection of partition values. -/
structure Partitions where
  /-- Collection to enumerate. -/
  items : ValuePath
  /-- Per-item binding. -/
  partition : Binding
  /-- Stable progress identity per item. -/
  progress : ValuePath
  /-- Child process and disposition. -/
  child : Child
  /-- Child payload. -/
  payload : ValuePath
  /-- Bounded fan-out. -/
  limits : WorkLimits
  /-- What to do after failure. -/
  failure : PartitionFailure
  /-- Optional selector of a capacity domain. -/
  capacity : Option ValuePath := none
  deriving Lean.ToJson, BEq

/-- A pure selector over a single collection element. -/
structure RowTerm (k : Scalar) where
  /-- Expression over element-relative field paths. -/
  term : Expression (List String) k
  deriving BEq

instance : Lean.ToJson (RowTerm k) := ⟨fun t =>
  Lean.toJson (Wire.expression (fun path => .entity path) t.term)⟩

/-- Scalar observations of a finite collection. Indices are zero-based. -/
inductive RowOp where
  /-- Count selected rows. -/
  | count
  /-- Select a field at a zero-based position. -/
  | elementAt (index : Nat) (field : List String)
  /-- Sum integer observations. -/
  | sum : RowTerm .integer → RowOp
  /-- Smallest integer observation. -/
  | minimum : RowTerm .integer → RowOp
  /-- Largest integer observation. -/
  | maximum : RowTerm .integer → RowOp
  /-- Existential predicate over selected rows. -/
  | any : RowTerm .flag → RowOp
  /-- Universal predicate over selected rows. -/
  | all : RowTerm .flag → RowOp
  deriving Lean.ToJson, BEq

/-- Path dependencies remain visible to the process linker. -/
structure BoundField extends ValuePath where
  /-- Collection operation and optional row filter. -/
  rows : Option (RowOp × Option (RowTerm .flag)) := none
  deriving BEq

/-- The optional predicate is absent on the wire for unfiltered reads. -/
structure RowSelection where
  /-- Bound collection path. -/
  source : List String
  /-- Scalar observation to perform. -/
  operation : RowOp
  /-- Optional filter evaluated before the observation. -/
  predicate? : Option (RowTerm .flag) := none
  deriving Lean.ToJson

/-- Preserve the original array encoding for ordinary paths. -/
inductive BoundOperand where
  /-- Observe a collection. -/
  | rows : RowSelection → BoundOperand
  /-- Read a scalar path. -/
  | value : List String → BoundOperand
  deriving Lean.ToJson

attribute [-instance] instToJsonBoundOperand
instance : Lean.ToJson BoundOperand := ⟨fun operand => match operand with
  | .value path => Lean.toJson path
  | .rows .. => instToJsonBoundOperand.toJson operand⟩

/-- Project a field onto the input or bound result namespace. -/
def boundField (p : BoundField) : Wire.Expr BoundOperand :=
  let wrap := fun path => match p.rows with
    | none => BoundOperand.value path
    | some (op, predicate) => .rows ⟨path, op, predicate⟩
  if p.binding == "input" then .command (wrap p.fields) else .entity (wrap (p.binding :: p.fields))

/-- Preserve the result index until the wire projection. -/
inductive Computation where
  /-- A typed expression over bound fields. -/
  | expr {k : Scalar} (term : Expression BoundField k)

instance : BEq Computation where
  beq
    | .expr (k := k) a, .expr (k := l) b => if h : l = k then a == (h ▸ b) else false

instance : Lean.ToJson Computation where
  toJson
    | .expr e => Lean.toJson (Wire.expression boundField e)

/-- Preserve the original path encoding for pinned policies. A computation
uses the default, empty path and supplies its own explicit operands. -/
structure PolicyValue extends ValuePath where
  /-- Pure expression, checked in the incoming token environment. -/
  computed? : Option Computation := none
  deriving Lean.ToJson, BEq

instance : Coe ValuePath PolicyValue := ⟨fun p => {toValuePath := p}⟩

/-- Dependencies of an expression, including both arms of a choice. -/
private def PolicyValue.inputs (v : PolicyValue) : List ValuePath :=
  match v.computed? with
  | none => [v.toValuePath]
  | some (.expr e) => paths e
where
  paths : {k : Scalar} → Expression BoundField k → List ValuePath
    | _, .lit _ => []
    | _, .field p => [p.toValuePath]
    | _, .eq a b | _, .le a b | _, .both a b | _, .add a b | _, .sub a b => paths a ++ paths b
    | _, .choose p a b => paths p ++ paths a ++ paths b
    | _, .scaleBy a _ => paths a

/-- An eligible interaction or timer, resolved exclusively by priority then ID. -/
inductive AwaitSource where
  /-- Typed interaction with optional reply obligation and guard. -/
  | interaction (contract : Ref) (input : Binding) (obligation : Option String) (guard : Option ValuePath)
  /-- A one-way interaction carrying a checked record local to its branch. -/
  | signal (input : Binding) (payload : Wire.Layout) (guard : Option PolicyValue)
  /-- A winning request creates exactly one obligation for its response family. -/
  | inbound (input : Binding) (payload : Wire.Layout) (guard : Option PolicyValue)
      (ticket : String) (responses : List Response)
  /-- Absolute deadline from the recorded environment. -/
  | timer (dueAt : PolicyValue)
  deriving Lean.ToJson, BEq

/-- One named candidate for an exclusive wait. -/
structure Clause where
  /-- Stable tie-break key. -/
  id : String
  /-- Arbitration priority. -/
  priority : Int
  /-- Interaction contract or absolute deadline. -/
  source : AwaitSource
  /-- Only the winning clause advances. -/
  next : Continuation
  deriving Lean.ToJson, BEq

/-- Eligible candidate from one activation. Timers have no emission. -/
structure AwaitCandidate where
  /-- Eligible alternative in the active wait. -/
  clause : Clause
  /-- Stable delivery identity, absent for a timer. -/
  emission : Option String

/-- Return UTF-16 code units for the same ordinal tie-breaks as the C# reference, including non-BMP identifiers. -/
def ordinalUnits (s : String) : List Nat := s.toList.flatMap fun c =>
  let n := c.toNat
  if n < 65536 then [n] else
    let offset := n - 65536
    [55296 + offset / 1024, 56320 + offset % 1024]

/-- Arbitrate all eligible clauses together, independent of delivery order. -/
def awaitWinner (eligible : List AwaitCandidate) : Option AwaitCandidate :=
  (eligible.mergeSort fun a b =>
    if a.clause.priority != b.clause.priority then decide (a.clause.priority > b.clause.priority)
    else if a.clause.id != b.clause.id then decide (ordinalUnits a.clause.id < ordinalUnits b.clause.id)
    else decide (ordinalUnits (a.emission.getD "") ≤ ordinalUnits (b.emission.getD ""))).head?

/-- Retention and handling of unmatched deliveries. -/
structure AwaitPolicy where
  /-- Retain delivery identities for at least this many milliseconds. This is not a deadline. -/
  retentionMs : Nat
  /-- Arrived after the deadline. -/
  late : Disposition := .reject
  /-- References a previous wait. -/
  stale : Disposition := .reject
  /-- Already recorded. -/
  duplicate : Disposition := .reusePriorDisposition
  /-- No such target instance. -/
  missing : MissingTarget := .reject
  deriving Lean.ToJson, BEq

/-- Optional loop-carried value with one contract across activations. -/
structure LoopState where
  /-- Initial value. -/
  initial : PolicyValue
  /-- Next value, selected at each recurrence. -/
  next : PolicyValue
  /-- Binding supplied to the next activation. -/
  output : Binding
  deriving Lean.ToJson, BEq

/-- Cross-activation progression with explicit termination budgets. -/
structure Recurrence where
  /-- Boolean controlling another occurrence. -/
  continueWhen : PolicyValue
  /-- Progress observation. -/
  progress : PolicyValue
  /-- Contract used to compare successive progress values. -/
  progressContract : Ref
  /-- Hard occurrence bound. -/
  maxOccurrences : Nat
  /-- Consecutive unchanged progress bound. -/
  maxUnchanged : Nat
  /-- Optional carried state. -/
  state : Option LoopState := none
  deriving Lean.ToJson, BEq

/-- Decision after binding the initial state, if any. The adapter records
only a repeat as a new activation. -/
inductive Recurrence.Decision where
  /-- The continuation predicate is false. -/
  | completed
  /-- The transfer budget is spent. -/
  | exhausted
  /-- The unchanged-progress limit was reached. -/
  | stalled
  /-- Resume with updated repeat and unchanged counters. -/
  | again (repeats unchanged : Nat)
  deriving BEq

/-- Reference rule for an evaluated guard and progress comparison. The first
observation establishes the baseline. Completion wins at the exact limit. -/
def Recurrence.decide (policy : Recurrence) (enabled : Bool)
    (repeats unchanged : Nat) (sameProgress : Bool) : Recurrence.Decision :=
  if !enabled then .completed
  else if repeats ≥ policy.maxOccurrences then .exhausted
  else
    let count := if repeats > 0 && sameProgress then unchanged + 1 else 0
    if count > policy.maxUnchanged then .stalled else .again (repeats + 1) count

/-- A named branch of a scheduled fork. Its entry can lead to any instruction,
including a wait or another scheduled fork. -/
structure ScheduledBranch where
  /-- Stable identity in the enclosing fork. -/
  id : String
  /-- Start at this continuation. -/
  entry : Continuation
  /-- Restrict parallelism in one named domain. -/
  capacity : Option String := none
  deriving Lean.ToJson, BEq

/-- A private member of a durable fork. -/
structure ForkJob where
  /-- Stable name used for addressing and tie breaking. -/
  id : String
  /-- Ordered projection into the pinned branch input schema. -/
  arguments : List (String × Computation)
  deriving Lean.ToJson, BEq

/-- One private workflow and the expression mapping its successful record
into the common join result. The local binding is visible only to this projection. -/
structure ProjectedJob where
  /-- Stable identity and parent-side arguments. -/
  job : ForkJob
  /-- Pinned workflow. -/
  process : Ref
  /-- Nominal invocation contract. -/
  contract : Ref
  /-- Private record name and nominal result contract. -/
  source : Binding
  /-- Exact successful child layout. -/
  payload : Wire.Layout
  /-- Ordered expressions for the common result fields. -/
  projection : List (String × PolicyValue)
  deriving Lean.ToJson, BEq

/-- One dependency level in a finite compensation scope. -/
structure ReceiptGroup where
  /-- Stable identity within the scope. -/
  id : String
  /-- Pinned request handler. -/
  process : Ref
  /-- Invocation contract. -/
  contract : Ref
  /-- Independent requests started together. -/
  jobs : List ForkJob
  /-- Successful forward handler outcome. -/
  accepted : String
  /-- Provider evidence authorizing reversal. -/
  receipt : Response
  /-- Provider evidence completing reversal. -/
  acknowledgement : Response
  /-- Outer to inner ownership. True marks explicit child compensation on close. -/
  owners? : Option (List (String × Bool)) := none
  deriving Lean.ToJson, BEq

/-- Adapter instructions with named continuation targets. They are visible
to analyzers even on hosts without the corresponding execution capabilities. -/
inductive Effect where
  /-- Invoke a transition through a scheduler with optional immutable commit evidence. -/
  | invokeTransition (transition : Ref) (subject payload : ValuePath)
      (next : Continuation) (receipt : Option Binding)
  /-- Bind an entire query result, optionally under a deadline and retry policy. -/
  | evaluateRelation (relation : Ref) (payload : ValuePath)
      (next : Continuation) (policy : Option ReadPolicy)
  /-- Start named continuations with one reciprocal join label. -/
  | fork (branches : List ScheduledBranch) (limits : WorkLimits) (join : String)
  /-- Advance once the owning fork satisfies its completion policy. -/
  | join (policy : JoinPolicy) (next : Continuation)
  /-- Request a typed effect and branch on its settled outcome. -/
  | request (contract : Ref) (payload : ValuePath) (settled : Option Binding)
      (compensation : Option Compensation) (outcomes : List Outcome)
  /-- A projected request with typed terminal branches and a bounded settlement window.
  A target addresses an open local registration. Its absence selects an external adapter. -/
  | exchange (contract : Ref) (target : Option ValuePath) (payload : Wire.Layout)
      (arguments : List (String × Computation)) (withinMs : Nat) (expired : Continuation)
      (branches : List Outcome)
  /-- Publish an event under its exact contract. -/
  | emitEvent (contract : Ref) (payload : ValuePath) (next : Continuation)
  /-- Deliver a signal to a selected target. -/
  | sendSignal (contract : Ref) (target payload : ValuePath) (next : Continuation)
  /-- Await one eligible interaction or timer, by priority then clause ID. -/
  | awaitMatch (clauses : List Clause) (policy : AwaitPolicy)
  /-- Wait until the selected instant. -/
  | timer (dueAt : ValuePath) (next : Continuation)
  /-- Discharge a specific reply obligation. -/
  | reply (contract : Ref) (obligation : String) (payload : ValuePath) (next : Continuation)
  /-- Record a continuation before another activation. -/
  | durableCut (resume : Continuation)
  /-- Start an owned process and branch on its terminal outcome. -/
  | invokeProcess (child : Child) (payload : ValuePath) (purpose : Purpose) (outcomes : List Outcome)
  /-- Invoke a pinned local process under one bounded, parent-owned attempt. -/
  | invokeOwned (process contract : Ref) (mapping : ChildMapping) (cancellation : Ownership)
      (arguments : List (String × Computation)) (withinMs : Nat) (branches : List Outcome)
  /-- Named durable branches. A quorum collects records, while settlement awaits every receipt. -/
  | forkOwned (process contract : Ref) (jobs : List ForkJob)
      (mode : JoinMode) (withinMs : Nat) (completed : Outcome) (failed : Continuation)
  /-- Select heterogeneous branch results under a single output contract. -/
  | forkProjected (branches : List ProjectedJob) (mode : JoinMode) (withinMs : Nat)
      (completed : Outcome) (failed : Continuation)
  /-- Close a finite sequence of receipt groups or reverse its confirmed prefix. -/
  | compensationScope (name : String) (groups : List ReceiptGroup)
      (completed refused intervention : Continuation) (withdraw : Option (Computation × Continuation))
  /-- Complete with a declared record, either forwarded intact or projected from scalar expressions. -/
  | completeRecord (response : Response) (source : Option String) (arguments : List (String × PolicyValue))
  /-- Execute bounded child work with explicit success and failure continuations. -/
  | forEachPartition (work : Partitions) (completed failed : Continuation)
  /-- Only a recorded activation may traverse the repeat edge. -/
  | repeatAcrossActivation (policy : Recurrence) (again completed exhausted stalled : Continuation)
  /-- Run the declared cleanup process on cancellation. -/
  | cancellationFinalizer (child : Child)
  deriving Lean.ToJson, BEq

/-- Reject zero work, impossible admission bounds and ambiguous capacity identities. -/
def WorkLimits.check (limits : WorkLimits) : Except String Unit := do
  unless limits.maximumItems > 0 && limits.maximumStartsPerActivation > 0 &&
      limits.minimumParallelism > 0 && limits.minimumParallelism ≤ limits.maximumParallelism do
    throw "invalid process work limits"
  let ids := limits.capacityDomains.map Prod.fst
  unless ids.eraseDups.length == ids.length &&
      limits.capacityDomains.all (fun (id, n) => !id.isEmpty && n > 0) do
    throw "invalid capacity domains"

private def Ref.check (r : Ref) : Except String Unit := do
  if r.id.trimAscii.isEmpty || r.revision == 0 || r.revision >= 2^53 then
    throw s!"invalid process reference '{r.id}@{r.revision}'"

private def Binding.check (b : Binding) : Except String Unit := do
  if b.name.trimAscii.isEmpty || b.name == "input" then throw "invalid process output binding"
  b.schema.check

/-- Check retry eligibility and total attempt budgets before selecting an adapter. -/
def ReadPolicy.check (p : ReadPolicy) : Except String Unit := do
  let codes := p.retryableFailureCodes
  if p.maxAttempts == 0 || p.timeoutMs == some 0 || (p.maxAttempts > 1 && codes.isEmpty) ||
      codes.contains "" || codes.eraseDups.length != codes.length then throw "invalid read policy"

/-- Both structured and scheduled forks share branch identity and threshold rules. -/
def JoinPolicy.check (p : JoinPolicy) (ids : List String) (limits : WorkLimits) :
    Except String Unit := do
  limits.check
  if p.mode matches .eventScope _ then throw "event scope requires scheduled branches"
  let n := ids.length
  let need := p.mode.threshold n
  if n < 2 || n > limits.maximumItems || ids.eraseDups.length != n || need == 0 || need > n then
    throw "invalid fork branches or join threshold"
  if let some projection := p.winners then
    projection.output.check
    if p.mode == .all || (projection.branches.map Prod.fst).mergeSort != ids.mergeSort then
      throw "invalid winning-branch projection"
  if let some edge := p.onCancellation then
    if let some output := edge.output then output.check

private def Child.check (child : Child) : Except String Unit := do
  child.process.check
  child.contract.check
  if child.returned.isEmpty || child.failed.isEmpty || child.returned == child.failed then
    throw "invalid child terminal mapping"

private def outcomes (branches : List Outcome) : Except String (List Continuation) := do
  let names := branches.map (·.caseId)
  if names.isEmpty || names.contains "" || names.eraseDups.length != names.length then
    throw "expected distinct named process outcomes"
  return branches.flatMap (fun b => b.next :: b.onCancellation.toList)

private def transfers : Effect → Except String (List Continuation)
  | .invokeTransition ref _ _ next receipt => do
    ref.check
    if let some b := receipt then b.check
    return [next]
  | .evaluateRelation ref _ next policy => do
    ref.check
    if let some p := policy then p.check
    return [next]
  | .fork branches limits _ => do
    limits.check
    for b in branches do
      if b.id.trimAscii.isEmpty || b.capacity.any (fun c => !(limits.capacityDomains.map Prod.fst).contains c) then
        throw "invalid scheduled branch"
    return branches.map (·.entry)
  | .join policy next => pure (next :: policy.onCancellation.toList)
  | .exchange ref target fields args ms expired branches => do
    ref.check
    unless ms > 0 && ms ≤ 86400000 && expired.output.isNone && branches.length ≤ maxAwaitClauses do
      throw "invalid request deadline or outcome count"
    if let some p := target then
      unless p.binding == "input" && p.fields.length == 1 do throw "expected direct request destination"
    unless fields.map Prod.fst == args.map Prod.fst do throw "request payload fields mismatch"
    for ((_, kind), (_, .expr (k := k) _)) in fields.zip args do
      unless (match k, kind with
        | .integer, .integer | .flag, .flag | .text, .text => true
        | _, _ => false) do throw "request argument type mismatch"
    let mut contracts := [ref]
    for b in branches do
      let some output := b.next.output | throw "missing response binding"
      if b.caseId.trimAscii.isEmpty || b.reply?.isNone || contracts.contains output.schema then
        throw "invalid typed response"
      if branches.any (·.onCancellation.isSome) then
        let some cancel := b.onCancellation | throw "missing request cancellation route"
        unless cancel.output == b.next.output && cancel.target != b.next.target do
          throw "expected distinct cancellation route with identical result binding"
      contracts := output.schema :: contracts
    return expired :: (← outcomes branches)
  | .request ref _ settled site branches => do
    ref.check
    if let some b := settled then b.check
    if site.any (fun s => s.scope.isEmpty) then throw "empty compensation scope"
    for b in branches do
      if let some fields := b.reply? then
        unless !fields.isEmpty && b.next.output.any (·.schema == ref) do
          throw "expected a nonempty reply under the request contract"
    outcomes branches
  | .emitEvent ref _ next | .sendSignal ref _ _ next => do ref.check; return [next]
  | .reply ref obligation _ next => do
    ref.check
    if obligation.isEmpty then throw "missing reply obligation"
    return [next]
  | .awaitMatch clauses policy => do
    let ids := clauses.map (·.id)
    if ids.isEmpty || ids.contains "" || ids.eraseDups.length != ids.length || policy.retentionMs == 0 then
      throw "invalid await clauses or retention"
    let legacy := clauses.any (fun c => c.source matches .interaction ..)
    if legacy && clauses.any (fun c => (c.source matches .signal ..) || (c.source matches .inbound ..)) then
      throw "cannot mix typed signals and legacy interactions"
    unless legacy do
      unless clauses.length ≤ maxAwaitClauses && policy.retentionMs ≤ 86400000 do
        throw "expected bounded alternatives"
    for clause in clauses do
      if clause.id.trimAscii.isEmpty then throw "blank clause id"
      if let .timer due := clause.source then
        if legacy && due.computed?.isSome then throw "legacy waits require a direct deadline"
      if let .inbound input _ _ ticket responses := clause.source then
        input.check
        if ticket.trimAscii.isEmpty || responses.isEmpty || responses.length > maxAwaitClauses ||
            (responses.map (·.contract)).eraseDups.length != responses.length ||
            (responses.map (·.outcome)).eraseDups.length != responses.length then
          throw "invalid request obligation or response family"
        for response in responses do
          response.contract.check
          if response.outcome.trimAscii.isEmpty then throw "blank response outcome"
      if let .signal input _ _ := clause.source then
        input.check
      if let .interaction ref input _ _ := clause.source then
        ref.check
        input.check
    return clauses.map (·.next)
  | .timer _ next | .durableCut next => pure [next]
  | .completeRecord response source args => do
    response.contract.check
    if response.outcome.isEmpty || (source.isSome && (!args.isEmpty || (source.getD "").trimAscii.isEmpty)) ||
        (source.isNone && args.map Prod.fst != response.payload.map Prod.fst) then
      throw "invalid structured completion"
    return []
  | .compensationScope name groups ok refused review withdraw => do
    let ids := groups.map (·.id)
    unless !name.trimAscii.isEmpty && !groups.isEmpty && groups.length ≤ 8 &&
        ids.eraseDups == ids && [ok, refused, review].all (·.output.isNone) do
      throw "expected one to eight distinct compensation groups and unbound exits"
    let mut seen := [name]
    let mut owns := [name]
    let mut keys : List String := []
    let mut previous : List (String × Bool) := []
    for g in groups do
      let path := g.owners?.getD []
      if path.length > 4 || g.owners? == some [] then throw "invalid compensation depth"
      for (owner, _) in path, j in [:path.length] do
        if previous.take (j+1) != path.take (j+1) then
          if owner.trimAscii.isEmpty || owner.contains "/" || seen.contains owner then
            throw "expected unique contiguous compensation scopes"
          seen := owner :: seen
      -- A compensated child removes its receipts before the parent closes.
      for (owner, reverse) in path.reverse do
        owns := owner :: owns
        if reverse then break
      let stem := String.intercalate "/" (path.map Prod.fst ++ [g.id])
      for job in g.jobs do
        let key := if g.jobs.length == 1 then stem else stem ++ "/" ++ job.id
        if keys.contains key then throw "duplicate scoped member identity"
        keys := key :: keys
      previous := path
      g.process.check
      g.contract.check
      g.receipt.contract.check
      g.acknowledgement.contract.check
      unless !g.id.trimAscii.isEmpty && !g.id.contains "/" && !g.accepted.isEmpty && !g.receipt.outcome.isEmpty &&
          !g.acknowledgement.outcome.isEmpty && g.jobs.all (fun j => !j.id.trimAscii.isEmpty) do
        throw "invalid scoped request or correction"
      if let [job] := g.jobs then
        unless job.id == g.id do throw "expected scoped step identity"
      else
        JoinPolicy.check {mode := .all} (g.jobs.map (·.id)) ⟨8, 8, 8, 1, []⟩
    unless seen.all owns.contains do throw "nested scope owns no receipts"
    if let some (.expr (k := kind) _, edge) := withdraw then
      unless (kind matches .flag) && edge.output.isNone do throw "invalid compensation guard"
    return [ok, refused, review] ++ withdraw.toList.map Prod.snd
  | .forkProjected branches mode ms ok bad => do
    JoinPolicy.check { mode } (branches.map (·.job.id)) ⟨8, 8, 8, 1, []⟩
    let some layout := ok.reply? | throw "missing projection layout"
    unless mode != .all && ms > 0 && ms ≤ 86400000 && ok.next.output.isSome &&
        ok.caseId == "completed" && ok.onCancellation.isNone && bad.output.isNone do
      throw "expected bounded any or required-count projection"
    for b in branches do
      b.process.check
      b.contract.check
      b.source.check
      unless !b.job.id.trimAscii.isEmpty && b.projection.map Prod.fst == layout.map Prod.fst do
        throw "invalid branch name or result projection"
    return [ok.next, bad]
  | .forkOwned process contract jobs mode ms ok bad => do
    process.check
    contract.check
    let names := jobs.map ForkJob.id
    JoinPolicy.check { mode } names ⟨8, 8, 8, 1, []⟩
    unless names.all (fun id => !id.trimAscii.isEmpty) && bad.output.isNone && ok.onCancellation.isNone do
      throw "expected named branches and plain failure edge"
    match mode with
    | .eventScope _ => throw "event scope requires scheduled branches"
    | .any | .requiredCount _ =>
      unless ms > 0 && ms ≤ 86400000 && ok.reply?.isSome &&
          ok.next.output.isSome && ok.caseId == "completed" do
        throw "invalid bounded winner projection"
    | .all =>
      unless ms == 0 && ok.reply?.isNone && ok.next.output.isNone && !ok.caseId.isEmpty do
        throw "invalid receipt barrier"
    return [ok.next, bad]
  | .invokeOwned process contract mapping cancellation _ ms branches => do
    process.check
    contract.check
    let ids := [mapping.completed, mapping.failed, mapping.cancelled, mapping.terminated]
    unless cancellation == .propagate && ms > 0 && ms ≤ 86400000 &&
        ids.all (fun id => !id.trimAscii.isEmpty) && ids.mergeSort == (branches.map (·.caseId)).mergeSort do
      throw "expected four mapped child outcomes and bounded propagation"
    for b in branches do
      if b.caseId == mapping.completed && b.reply?.isSome then
        let some output := b.next.output | throw "missing structured child result"
        output.schema.check
        unless b.onCancellation.isNone do throw "unexpected cancellation edge"
        continue
      let schema := if b.caseId == mapping.completed then some process
        else if b.caseId == mapping.failed then some (⟨"process/childFailure", 1⟩ : Ref)
        else none
      unless b.next.output.map (·.schema) == schema && b.reply?.isNone && b.onCancellation.isNone do
        throw "invalid child result binding"
    outcomes branches
  | .invokeProcess child _ _ branches => do child.check; outcomes branches
  | .forEachPartition work ok bad => do
    work.limits.check
    unless work.limits.maximumStartsPerActivation ≤ work.limits.maximumItems &&
        work.limits.maximumParallelism ≤ work.limits.maximumItems &&
        work.capacity.isNone == work.limits.capacityDomains.isEmpty &&
        work.limits.capacityDomains.all (fun d => !d.1.trimAscii.isEmpty) do
      throw "invalid partition limits or capacity domains"
    work.child.check
    work.partition.check
    return [ok, bad]
  | .repeatAcrossActivation policy again ok exhausted stalled => do
    policy.progressContract.check
    if let some s := policy.state then s.output.check
    unless policy.maxUnchanged < policy.maxOccurrences do throw "invalid recurrence bounds"
    return [again, ok, exhausted, stalled]
  | .cancellationFinalizer child => do child.check; return []

/-- The linker must prove ownership by a finite scope before admitting a
typed wait without a fallback deadline. -/
def Effect.requiresScope : Effect → Bool
  | .awaitMatch clauses _ => !clauses.any (fun c => c.source matches .timer .. | .interaction ..)
  | _ => false

/-- Structural validation and complete enumeration of control transfers.
Contract resolution and durable lifecycle analysis belong to target admission. -/
def Effect.edges (instruction : Effect) : Except String (List Continuation) := do
  let edges ← transfers instruction
  for edge in edges do
    if let some b := edge.output then b.check
  return edges

/-- One observation offered to a registered child wait. Times are absolute
milliseconds supplied by the adapter. No observation names a continuation. -/
inductive WaitObservation where
  /-- A new activation after a committed cut. -/
  | «continue»
  /-- The adapter observed time advancing, in milliseconds. -/
  | clock : Int → WaitObservation
  /-- A payload-free signal arrived under an exact contract at the given millisecond. -/
  | delivered (contract : Ref) («at» : Int)
  deriving Lean.ToJson, Lean.FromJson

/-- A committed checkpoint resumes on activation. The persisted token is `continue`. -/
@[match_pattern] abbrev WaitObservation.activate := WaitObservation.«continue»

/-- Reference decision for an admitted cut, timer or signal/deadline pair.
The adapter checks registration and deduplicates deliveries before calling.
An ineligible observation leaves the wait active. The first accepted delivery
wins, including a signal delivered exactly at its higher-priority boundary. -/
def Effect.resumeWait (effect : Effect) (deadline : ValuePath → Except String Int)
    (previous : Option Int) (observation : WaitObservation)
    (enabled : ValuePath → Except String Bool := fun _ => throw "unbound signal guard") :
    Except String (Option Continuation) := do
  let time := match observation with
    | .activate => none
    | .clock t | .delivered _ t => some t
  if previous.any (fun prior => time.any (· < prior)) then return none
  match effect with
  | .durableCut next =>
    if let .activate := observation then return some next
  | .timer path next =>
    if let .clock t := observation then
      if t ≥ (← deadline path) then return some next
  | .awaitMatch [notice, timeout] _ =>
    let .interaction contract _ none guard := notice.source | throw "expected a signal without obligation"
    let .timer path := timeout.source | throw "expected a deadline"
    unless notice.priority < timeout.priority do throw "expected signal priority before deadline"
    if path.computed?.isSome then throw "expected direct deadline"
    let due ← deadline path.toValuePath
    match observation with
    | .clock t => if t ≥ due then return some timeout.next
    | .delivered actual t =>
      if actual == contract && t ≤ due then
        if let some path := guard then
          unless ← enabled path do return none
        return some notice.next
    | .activate => pure ()
  | _ => throw "unsupported child wait"
  return none

/-- Explicit value dependencies for checking the workflow input and inspecting
adapter data flow. Availability of adapter outputs is scheduler-specific. -/
def Effect.inputs : Effect → List ValuePath
  | .completeRecord _ source args => source.toList.map (fun name => {binding := name}) ++
      args.flatMap fun (_, term) => term.inputs
  | .compensationScope _ groups _ _ _ withdraw =>
      (withdraw.toList.flatMap fun (term, _) => PolicyValue.inputs {computed? := some term}) ++
      groups.flatMap fun g => g.jobs.flatMap fun job =>
        job.arguments.flatMap fun (_, term) => PolicyValue.inputs {computed? := some term}
  | .forkProjected branches .. => branches.flatMap fun b =>
      (b.job.arguments.flatMap fun (_, term) => PolicyValue.inputs {computed? := some term}) ++
      ((b.projection.flatMap fun (_, term) => term.inputs).filter (·.binding != b.source.name))
  | .forkOwned _ _ jobs .. => jobs.flatMap fun job => job.arguments.flatMap fun (_, term) =>
      PolicyValue.inputs {computed? := some term}
  | .invokeOwned _ _ _ _ args .. => args.flatMap fun (_, term) =>
      PolicyValue.inputs {computed? := some term}
  | .exchange _ target _ args .. => target.toList ++ args.flatMap fun (_, term) =>
      PolicyValue.inputs {computed? := some term}
  | .invokeTransition _ subject payload .. | .sendSignal _ subject payload _ => [subject, payload]
  | .request _ payload .. | .emitEvent _ payload _ | .evaluateRelation _ payload ..
  | .reply _ _ payload _ | .invokeProcess _ payload .. | .timer payload _ => [payload]
  | .join policy _ => policy.winners.toList.flatMap (fun w => w.branches.map Prod.snd)
  | .awaitMatch clauses _ => clauses.flatMap fun c =>
    match c.source with
    | .timer path => path.inputs
    | .inbound _ _ guard .. | .signal _ _ guard => guard.toList.flatMap PolicyValue.inputs
    | .interaction _ _ _ guard => guard.toList
  | .forEachPartition p .. => [p.items, p.progress, p.payload] ++ p.capacity.toList
  | .repeatAcrossActivation p .. =>
    p.continueWhen.inputs ++ p.progress.inputs ++ p.state.toList.flatMap (fun s => s.initial.inputs ++ s.next.inputs)
  | .fork .. | .durableCut .. | .cancellationFinalizer .. => []

/-- Stable order for independent branches. The priority of wait clauses and
the field order of record paths are preserved. -/
def Effect.canonical : Effect → Effect
  | .fork branches limits label => .fork (branches.mergeSort (fun a b => a.id ≤ b.id)) limits label
  | .join policy next =>
    match policy.mode with
    | .eventScope handlers =>
      .join {policy with mode := .eventScope (handlers.mergeSort fun a b => ordinalUnits a.1 ≤ ordinalUnits b.1)} next
    | _ => .join policy next
  | other => other

/-- Minimum lifetime of an accepted workflow invocation, independent of its executor. -/
inductive WorkflowDurability where
  /-- The application permits host-local admission. A deployment may retain more. -/
  | optional
  /-- Retain admission and terminal status and rediscover pending work after restart. -/
  | required
  deriving Lean.ToJson, BEq

/-- Recovery demand for workflows crossing a host interruption. -/
inductive Recovery where
  /-- No explicit attempt policy. Durable admission defaults to continuing the same attempt. -/
  | ephemeral
  /-- Resume the recorded attempt. -/
  | continueAttempt
  /-- Start a fresh attempt on interruption. -/
  | restartAttempt
  deriving Lean.ToJson, BEq

end Cohesive.Portable.IR.Process
