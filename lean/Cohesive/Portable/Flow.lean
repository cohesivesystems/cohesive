import Cohesive.Portable.InteractionGraph

/-!
# Logical flows

A declaration selects one direction between existing computation interfaces.
Linking is independent of deployment. It retains both checked ports and the
declaration site, and never stores the reference interpreter's function.
-/
namespace Cohesive.Portable
open InteractionGraph

namespace Flow

/-- Delivery at the receiving port, independent of any subsequent state commit. -/
inductive Delivery where
  /-- Deliveries must belong to this session. Loss, duplication and reordering are allowed. -/
  | bestEffort
  /-- Loss is possible. Repeated logical delivery is forbidden. -/
  | atMostOnce
  /-- Require delivery under the declared recovery assumptions. Repeats are possible. -/
  | atLeastOnce
  /-- Both obligations hold inside this protocol boundary only. -/
  | protocolExactlyOnce
  deriving BEq, Lean.ToJson

/-- Semantic order domain. A named scope requires an explicit match. -/
inductive Ordering where
  /-- The consumer does not observe order. -/
  | unordered
  /-- One order over this channel. -/
  | total
  /-- A named domain shared by the producer and consumer, e.g. a per-line order. -/
  | named (domain : String)
  deriving BEq, Lean.ToJson

/-- Recovery demand. Keeping unsettled work and replaying settled history
are distinct obligations. -/
inductive Recovery where
  /-- No recovery across interruption is requested. -/
  | none
  /-- Preserve outstanding work until durable settlement. -/
  | untilSettled
  /-- Resume from an ordered position within the given minimum window. -/
  | replay (minimumMs : Nat)
  /-- Keep pending work through settlement and support a bounded replay window. -/
  | untilSettledAndReplay (minimumMs : Nat)
  deriving BEq, Lean.ToJson

/-- Replay and durable pending work are independent obligations. -/
def Recovery.history? : Recovery → Option Nat
  | .replay ms | .untilSettledAndReplay ms => some ms
  | .none | .untilSettled => Option.none

/-- Whether unacknowledged work must survive interruption. -/
def Recovery.requiresPending : Recovery → Bool
  | .untilSettled | .untilSettledAndReplay _ => true
  | .none | .replay _ => false

/-- Where one valid matching occurrence must settle. All guarantees are
scoped to this flow revision. Progress assumes eventual target availability. -/
inductive Settlement where
  /-- Only delivery to the receiving port is required. -/
  | delivery
  /-- One durable command decision, including a conclusive domain refusal. -/
  | commandOnce
  /-- One durable workflow admission. Completion is a separate obligation. -/
  | admissionOnce
  deriving BEq, Lean.ToJson

/-- Observable requirements for one direction. These contain no provider choices. -/
structure Requirements where
  /-- Permitted loss and repetition at the receiving port. -/
  delivery : Delivery
  /-- Ordering required by this consumer. -/
  ordering : Ordering := .unordered
  /-- Lifetime required by this consumer. -/
  recovery : Recovery := .none
  /-- Required destination boundary, independent of protocol duplicates. -/
  settlement : Settlement := .delivery
  deriving BEq, Lean.ToJson

/-- Direct wiring needs a common protocol. A relational flow connects
two distinct protocols through its own typed transformation site. -/
inductive Connection where
  /-- Infer a unique shared boundary or select one explicitly. -/
  | direct (via : Option Boundary)
  /-- Consume one occurrence and map it to the destination argument. -/
  | through (stream : Node)
  /-- Fold each distinct delivery into private keyed state before mapping. -/
  | scan (stream : Node)
  /-- Per-window state with authoritative progress and safe retirement. -/
  | windowed (stream : Node)
  deriving BEq, Lean.ToJson

/-- Name the outer computations. A direct connection can infer a unique shared
boundary. A relational connection resolves two boundaries independently. -/
structure Declaration where
  /-- Stable flow name and revision, independent of its channel. -/
  target : IR.Ref
  /-- Exact owner of the output. -/
  origin : Node
  /-- Exact owner of the input. -/
  destination : Node
  /-- Direct handoff or a named composition through a relational computation. -/
  connection : Connection := .direct none
  /-- Authored obligations for this direction only. -/
  requires : Requirements
  /-- Diagnostic location of this declaration. -/
  location : String
  deriving BEq, Lean.ToJson

/-- Reasons a logical flow cannot be admitted. -/
inductive Problem where
  /-- Invalid name or revision. -/
  | invalidIdentity
  /-- Each flow name selects one declaration in this scope. -/
  | duplicateIdentity
  /-- The same direct handoff cannot be assigned two independent policies. -/
  | duplicateRoute
  /-- Named order must identify its semantic domain. -/
  | emptyDomain
  /-- Replay requires a positive duration and a defined order. -/
  | invalidReplay
  /-- The receiving port cannot establish this destination boundary. -/
  | invalidSettlement (required : Settlement)
  /-- Missing or stale computation, including references to contract vertices. -/
  | missing (node : Node)
  /-- Conflicting computation definitions. -/
  | duplicateNode (node : Node)
  /-- No common role, or the specified role is absent. -/
  | disconnected
  /-- Multiple candidate pairs. Select a unique boundary explicitly. -/
  | ambiguous
  /-- The two selected ports fail the shared type or origin check. -/
  | incompatible (reason : Mismatch)
  deriving BEq, Lean.ToJson

/-- A linking failure retains both selectors, identity and source. -/
structure Diagnostic where
  /-- Offending declaration. -/
  declaration : Declaration
  /-- Structured reason for rejection. -/
  problem : Problem
  deriving BEq, Lean.ToJson

/-- Shared identity bound for flows, channel profiles and evidence. -/
def validRef (r : IR.Ref) : Bool :=
  -- Also reduces in declaration proofs, where slice trimming is opaque.
  let chars := r.id.toList
  chars.any (!·.isWhitespace) && !chars.contains '\x00' && r.revision > 0 && r.revision < 2^53

/-- A named order refers to a nonempty semantic domain. -/
def Ordering.valid : Ordering → Bool
  | .named domain => !domain.trimAscii.isEmpty && !domain.contains '\x00'
  | .unordered | .total => true

end Flow

/-- One named composition between a source and a sink. A request and a response are separate
directions. The underlying application owns their correlation and settlement. -/
structure Flow where
  private mk ::
  /-- Application or standalone graph revision in which the ports were checked. -/
  scope : IR.Ref
  /-- Exact source selectors, requirements and provenance. -/
  declaration : Flow.Declaration
  /-- Output of the original producer, before any filtering or projection. -/
  source : Source
  /-- Actual destination input after any transformation and argument mapping. -/
  sink : Sink
  deriving BEq, Lean.ToJson

namespace Flow

/-- Inferring a direct boundary or naming it produces the same route.
Independently named transformations own separate occurrence histories even
when their outer ports agree. -/
def sameRoute (f : Flow) (d : Declaration) (role : Boundary) : Bool :=
  match f.declaration.connection, d.connection with
  | .direct _, .direct _ => f.declaration.origin == d.origin &&
      f.declaration.destination == d.destination && f.source.boundary == role
  | .direct _, _ | _, .direct _ => false
  | _, _ => f.declaration.target == d.target

private def resolve (catalog : Array Computation) (n : Node) : Except Problem Computation := do
  let mut found := none
  for c in catalog do
    if c.node == n then
      if found.isSome then throw (.duplicateNode n)
      found := some c
  let some c := found | throw (.missing n)
  return c

-- Check each edge independently. Equality of a source row and the eventual
-- argument would be too strong for projections and too weak for routing.
private def connect (origin destination : Computation) (via : Option Boundary) :
    Except Problem (Source × Sink) := do
  let mut found := none
  for source in origin.outputs do
    if via.all (· == source.boundary) then
      for sink in destination.inputs do
        if sink.boundary == source.boundary then
          if found.isSome then throw .ambiguous
          found := some (source, sink)
  let some (source, sink) := found | throw .disconnected
  let _ ← (source.connect sink).mapError Problem.incompatible
  return (source, sink)

private def linkOne (scope : IR.Ref) (catalog : Array Computation) (d : Declaration)
    (prior : Array Flow) : Except Problem Flow := do
  unless validRef scope && validRef d.target do throw .invalidIdentity
  if prior.any (·.declaration.target.id == d.target.id) then throw .duplicateIdentity
  unless d.requires.ordering.valid do throw .emptyDomain
  if let some ms := d.requires.recovery.history? then
    if ms == 0 || d.requires.ordering == .unordered then throw .invalidReplay
  let origin ← resolve catalog d.origin
  let destination ← resolve catalog d.destination
  let (source, sink) ← match d.connection with
    | .direct via => do
      unless d.requires.settlement == .delivery do
        throw (.invalidSettlement d.requires.settlement)
      connect origin destination via
    | .through stream | .scan stream | .windowed stream => do
      let stage ← resolve catalog (.transform d.target)
      let (source, _) ← connect origin stage (some (.occurrence stream))
      let (_, sink) ← connect stage destination (some (.argument d.destination))
      match d.destination, d.requires.settlement with
      | .definition .transition _, .commandOnce | .definition .workflow _, .admissionOnce
      | _, .delivery => pure ()
      | _, settlement => throw (.invalidSettlement settlement)
      pure (source, sink)
  if prior.any (·.sameRoute d source.boundary) then
    throw .duplicateRoute
  return ⟨scope, d, source, sink⟩

/-- Link a set of named directions against a standalone computation catalog.
Retain author order, reject conflicting policies and return no partial graph. -/
def link (scope : IR.Ref) (catalog : Array Computation) (declarations : List Declaration) :
    Except Diagnostic (Array Flow) := do
  let mut result := #[]
  for d in declarations do
    result := result.push (← (linkOne scope catalog d result).mapError (⟨d, ·⟩))
  return result

end Flow

/-- Link against the exact derived application or deployment interfaces.
Static interaction sites and their multiplicity remain intact. -/
def InteractionGraph.linkFlows (g : InteractionGraph) (declarations : List Flow.Declaration) :=
  Flow.link g.application g.computations declarations

end Cohesive.Portable
