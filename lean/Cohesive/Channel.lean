import Cohesive.Portable.Flow

/-!
# Conditional channel matching

Check a group of directed flows assigned to one channel. A variant describes
one coherent configuration and its evidence, including any composed protocol.
Alternatives are assessed independently. No provisioned resource, proved
provider behavior or business-effect atomicity follows from a match.
-/
namespace Cohesive
open Portable

namespace Channel

/-- Units accepted at the channel input. Alternatives of one channel
must expose the same service to the application. -/
inductive Payload where
  /-- Any unit compatible with the linked ports. -/
  | any
  /-- A prepared relational invocation with a stable occurrence and flow. -/
  | invocation
  deriving BEq, Lean.ToJson

/-- Independent facts about the configured protocol at the receiving boundary.
A composed claim must cover the whole protocol under the cited assumptions. -/
inductive Facility where
  /-- Deliver only unmodified units previously sent on this exact logical
  direction in the same session. Loss, duplication and reordering are allowed. -/
  | scopedDelivery
  /-- Reliable delivery with retry until progress under the evidence assumptions. -/
  | reliableRetry
  /-- A logical delivery cannot be observed twice inside the protocol boundary. -/
  | duplicateSuppression
  /-- Unsettled work survives interruption until settlement. -/
  | durablePending
  /-- Equal-valued occurrences retain distinct identities through delivery. -/
  | occurrenceIdentity
  /-- Each logical flow has independent routing and progress on this channel. -/
  | independentFlows
  /-- Serialize attempts by scoped identity, compare full evidence and
  reuse the retained result. Conflicting evidence cannot advance. -/
  | exactReplay
  /-- The command decision, its effects, receipt and dequeue commit together. -/
  | atomicCommandReceipt
  /-- Journal admission, receipt and dequeue commit together. -/
  | atomicAdmissionReceipt
  deriving BEq, Lean.ToJson

/-- One indivisible configuration. Evidence pins the assumptions for this
variant, including the mapping from any physical key to the named domain. -/
structure Variant where
  /-- Exact configuration identity within this channel. -/
  target : IR.Ref
  /-- Attributable reference for the entire bundle of claims. -/
  evidence : IR.Ref
  /-- Positive capabilities. Absence supplies no evidence. -/
  facilities : List Facility
  /-- Ordering visible to the receiver under this configuration. -/
  ordering : Flow.Ordering := .unordered
  /-- Replay by an ordered position over retained history, in milliseconds.
  A latest-value store or durable pending queue supplies no such window. -/
  historyMs : Option Nat := none
  deriving BEq, Lean.ToJson

/-- Failures in the proposed binding or capability catalog itself. -/
inductive Invalid where
  /-- A binding must select at least one logical direction. -/
  | emptyBinding
  /-- All linked flows must belong to one exact graph. -/
  | mixedScopes
  /-- An already bound flow identity was supplied again. -/
  | duplicateFlow (target : IR.Ref)
  /-- Separately linked groups cannot assign two policies to one direct handoff. -/
  | duplicateRoute (target : IR.Ref)
  /-- No valid channel identity or configurations. -/
  | invalidChannel
  /-- Conflicting configuration identity within the profile. -/
  | duplicateVariant (target : IR.Ref)
  /-- Invalid identity, evidence, ordering, facility set or replay claim. -/
  | invalidVariant (target : IR.Ref)
  deriving BEq, Lean.ToJson

/-- A typed explanation of one unfulfilled demand. -/
inductive Gap where
  /-- A direct port transfer has no prepared invocation or scoped receipt key. -/
  | invocationRequired
  /-- No evidence for this required facility in the candidate. -/
  | missing (facility : Facility)
  /-- An alternative domain cannot establish the requested order. -/
  | order (required observed : Flow.Ordering)
  /-- No positioned history, or an insufficient retention period. -/
  | history (minimumMs : Nat) (availableMs : Option Nat)
  deriving BEq, Lean.ToJson

/-- What prevents a particular direction from using this variant. -/
structure Rejection where
  /-- Exact logical direction, independent of deployment. -/
  flow : IR.Ref
  /-- Source of the demand. -/
  source : String
  /-- Missing evidence or incompatible limits. -/
  reason : Gap
  deriving BEq, Lean.ToJson

/-- All gaps for one concrete configuration, in declaration order. -/
structure Assessment where
  /-- Evaluated configuration with its supporting evidence. -/
  variant : Variant
  /-- An empty list is a conditional match for the entire group. -/
  rejections : Array Rejection
  deriving BEq, Lean.ToJson

/-- Inspectable outcome. Alternatives are sorted by exact variant name. -/
structure Report where
  /-- Linked graph revision. -/
  scope : IR.Ref
  /-- Channel profile under consideration. -/
  channel : IR.Ref
  /-- Directions that must coexist in the selected configuration. -/
  flows : Array IR.Ref
  /-- Per-variant decisions, including rejected alternatives. -/
  alternatives : Array Assessment
  deriving BEq, Lean.ToJson

/-- Deterministic first complete match. A partial match is never usable. -/
def Report.selected? (r : Report) : Option Variant :=
  (r.alternatives.find? (·.rejections.isEmpty)).map (·.variant)

/-- Selection always has a single recorded configuration with no rejected
directions. The truth of its external claims is a separate obligation. -/
theorem Report.selected_complete {r : Report} {v : Variant} (h : r.selected? = some v) :
    ∃ a ∈ r.alternatives, a.variant = v ∧ a.rejections.isEmpty = true := by
  unfold selected? at h
  obtain ⟨a, found, eq⟩ := Option.map_eq_some_iff.mp h
  have complete := Array.find?_some found
  exact ⟨a, Array.mem_of_find?_eq_some found, eq, complete⟩

private def Variant.valid (v : Variant) : Bool :=
  Flow.validRef v.target && Flow.validRef v.evidence && v.ordering.valid &&
  v.facilities.eraseDups == v.facilities &&
  v.historyMs.all (fun ms => ms > 0 && v.ordering != .unordered)

/-- Premises for a single settled outcome. A protocol duplicate filter alone
cannot establish the atomicity of any destination. Conversely these premises
permit repeated delivery attempts at the receiving port. -/
def settlementNeeds : Flow.Settlement → List Facility
  | .delivery => []
  | .commandOnce => [.reliableRetry, .durablePending, .occurrenceIdentity, .exactReplay, .atomicCommandReceipt]
  | .admissionOnce => [.reliableRetry, .durablePending, .occurrenceIdentity, .exactReplay, .atomicAdmissionReceipt]

/-- Expand the obligations for one direction. Group sharing adds an
independent progress requirement even if the payloads are identical. -/
def required (f : Flow) (shared : Bool) : List Facility := Id.run do
  let r := f.declaration.requires
  let mut needed : List Facility := match r.delivery with
    | .bestEffort => [.scopedDelivery]
    | .atLeastOnce => [.reliableRetry]
    | .atMostOnce => [.duplicateSuppression]
    | .protocolExactlyOnce => [.reliableRetry, .duplicateSuppression]
  if r.recovery == .untilSettled then needed := needed ++ [.durablePending]
  if let .occurrence _ := f.source.boundary then needed := needed ++ [.occurrenceIdentity]
  if shared then needed := needed ++ [.independentFlows]
  return (needed ++ settlementNeeds r.settlement).eraseDups

/-- Compare one linked direction to an exact variant. Protocol routes use
the same capability rules as application channel assessment. -/
def gaps (payload : Payload) (v : Variant) (f : Flow) (shared : Bool) : Array Gap := Id.run do
  let r := f.declaration.requires
  let mut missing := ((required f shared).filter (!v.facilities.contains ·)).toArray.map Gap.missing
  if payload == .invocation then
    if let .direct _ := f.declaration.connection then missing := missing.push .invocationRequired
  if r.ordering != .unordered && r.ordering != v.ordering then
    missing := missing.push (.order r.ordering v.ordering)
  if let .replay ms := r.recovery then
    if v.historyMs.getD 0 < ms then missing := missing.push (.history ms v.historyMs)
  return missing

end Channel

/-- A channel supply is independent of application flow declarations. -/
structure Channel where
  /-- Versioned channel profile, independent of configuration order. -/
  target : IR.Ref
  /-- Mutually exclusive ways to realize this channel. -/
  variants : List Channel.Variant
  /-- The common input accepted by every configuration. -/
  payload : Channel.Payload := .any
  deriving BEq, Lean.ToJson

namespace Channel

/-- Check a supply independently of the consumer. Protocol construction
and application admission use the same deterministic variant order. -/
def checkedVariants (channel : Channel) : Except Invalid (List Variant) := do
  unless Flow.validRef channel.target && !channel.variants.isEmpty do throw .invalidChannel
  let sorted := channel.variants.mergeSort (fun a b => a.target.id <= b.target.id)
  let mut prior := none
  for v in sorted do
    unless v.valid do throw (.invalidVariant v.target)
    if prior == some v.target.id then throw (.duplicateVariant v.target)
    prior := some v.target.id
  return sorted

/-- Evaluate the entire binding against each variant. No capabilities are
borrowed from another configuration, even for different subscribers. -/
def assess (channel : Channel) (directions : Array Flow) : Except Invalid Report := do
  let some first := directions[0]? | throw .emptyBinding
  let mut names := #[]
  for f in directions, i in [:directions.size] do
    if f.scope != first.scope then throw .mixedScopes
    let target := f.declaration.target
    if names.any (fun (n : IR.Ref) => n.id == target.id) then throw (.duplicateFlow target)
    for j in [:i] do
      if let some earlier := directions[j]? then
        if earlier.sameRoute f.declaration f.source.boundary then throw (.duplicateRoute target)
    names := names.push target
  let mut results := #[]
  for v in ← channel.checkedVariants do
    let mut rejected := #[]
    for f in directions do
      for gap in gaps channel.payload v f (directions.size > 1) do
        rejected := rejected.push (⟨f.declaration.target, f.declaration.location, gap⟩ : Rejection)
    results := results.push (⟨v, rejected⟩ : Assessment)
  return ⟨first.scope, channel.target, names, results⟩

end Channel
end Cohesive
