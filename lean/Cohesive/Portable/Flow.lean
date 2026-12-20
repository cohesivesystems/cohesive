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
  deriving BEq, Lean.ToJson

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

/-- Source declaration. A unique shared boundary can be inferred from the
two computations. Use an explicit selector for multi-port pairs. -/
structure Declaration where
  /-- Stable flow name and revision, independent of its channel. -/
  target : IR.Ref
  /-- Exact owner of the output. -/
  origin : Node
  /-- Exact owner of the input. -/
  destination : Node
  /-- Restrict both ends to this protocol role before checking compatibility. -/
  via : Option Boundary := none
  /-- Authored obligations for this direction only. -/
  requires : Requirements
  /-- Diagnostic location of this declaration. -/
  source : String
  deriving BEq, Lean.ToJson

/-- Reasons a logical flow cannot be admitted. -/
inductive Problem where
  /-- Invalid name or revision. -/
  | invalidIdentity
  /-- Each flow name selects one declaration in this scope. -/
  | duplicateIdentity
  /-- The same output and input cannot be assigned two independent policies. -/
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
  !r.id.trimAscii.isEmpty && !r.id.contains '\x00' && r.revision > 0 && r.revision < 2^53

/-- A named order refers to a nonempty semantic domain. -/
def Ordering.valid : Ordering → Bool
  | .named domain => !domain.trimAscii.isEmpty && !domain.contains '\x00'
  | .unordered | .total => true

end Flow

/-- One checked, directed connection. A request and a response are separate
directions. The underlying application owns their correlation and settlement. -/
structure Flow where
  private mk ::
  /-- Application or standalone graph revision in which the ports were checked. -/
  scope : IR.Ref
  /-- Exact source selectors, requirements and provenance. -/
  declaration : Flow.Declaration
  /-- Resolved value at the sending computation. -/
  send : Port .output
  /-- Resolved input including any publisher restriction. -/
  receive : Port .input
  deriving BEq, Lean.ToJson

namespace Flow

/-- Exact port pair, independent of the flow name or whether via was inferred.
The same route cannot have conflicting demands in one binding. -/
def sameRoute (f : Flow) (d : Declaration) (role : Boundary) : Bool :=
  f.declaration.origin == d.origin && f.declaration.destination == d.destination &&
    f.send.boundary == role

private def resolve (catalog : Array Computation) (n : Node) : Except Problem Computation := do
  let mut found := none
  for c in catalog do
    if c.node == n then
      if found.isSome then throw (.duplicateNode n)
      found := some c
  let some c := found | throw (.missing n)
  return c

private def linkOne (scope : IR.Ref) (catalog : Array Computation) (d : Declaration)
    (prior : Array Flow) : Except Problem Flow := do
  unless validRef scope && validRef d.target do throw .invalidIdentity
  if prior.any (·.declaration.target.id == d.target.id) then throw .duplicateIdentity
  unless d.requires.ordering.valid do throw .emptyDomain
  if let .replay ms := d.requires.recovery then
    if ms == 0 || d.requires.ordering == .unordered then throw .invalidReplay
  let origin ← resolve catalog d.origin
  let destination ← resolve catalog d.destination
  -- Never choose by declaration order, or silently skip an unresolved pair.
  let mut found := none
  for send in origin.outputs do
    if d.via.all (· == send.boundary) then
      for recv in destination.inputs do
        if recv.boundary == send.boundary then
          if found.isSome then throw .ambiguous
          found := some (send, recv)
  let some (send, recv) := found | throw .disconnected
  if d.requires.settlement != .delivery then
    let .receiver _ := d.destination | throw (.invalidSettlement d.requires.settlement)
    let .occurrence _ := send.boundary | throw (.invalidSettlement d.requires.settlement)
    unless destination.outputs.any (fun port =>
      match port.boundary, d.requires.settlement with
      | .argument (.definition .transition _), .commandOnce
      | .argument (.definition .workflow _), .admissionOnce => true
      | _, _ => false) do throw (.invalidSettlement d.requires.settlement)
  let _ ← (send.connect recv).mapError Problem.incompatible
  if prior.any (·.sameRoute d send.boundary) then
    throw .duplicateRoute
  return ⟨scope, d, send, recv⟩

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
