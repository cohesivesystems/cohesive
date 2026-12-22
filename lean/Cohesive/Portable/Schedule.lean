import Cohesive.Portable.Link
import Cohesive.Portable.Lower

/-!
# Request, notification and deadline scheduling

Compile one bounded graph shape into its reachable activation states. The
runtime interprets the table and records observations. Only the adapter sees a
clock, a journal or a transport. Every outgoing action is explicit. In
particular, delivery and publication may settle in either order.
-/
namespace Cohesive.Portable.Schedule
open IR.Process
open Lean (Json toJson)

/-- Observations supplied by the adapter. Acceptance carries an opaque receipt.
A cancellation only targets a settled request with outstanding work. -/
inductive Observation where
  /-- The request produced a receipt. -/
  | accept
  /-- The request was refused. -/
  | refuse
  /-- Publication of the receipt was acknowledged. -/
  | published
  /-- An eligible interaction arrived. -/
  | delivered
  /-- A clock observation reached the deadline. -/
  | expired
  /-- The operator requested cleanup. -/
  | cancel
  /-- The finalizer completed. -/
  | cleaned
  /-- The finalizer failed. -/
  | reconcile
  deriving BEq, Lean.ToJson

/-- The finite sets of outstanding obligations in this schedule. -/
inductive Phase where
  /-- Await request settlement. -/
  | request
  /-- Notification and interaction are both outstanding. -/
  | parallel
  /-- Only the interaction is pending. -/
  | waiting
  /-- The interaction won. Drain the outstanding publication. -/
  | publishing
  /-- The timer won. Drain the outstanding publication. -/
  | draining
  /-- The cancellation finalizer owns the receipt. -/
  | cleanup
  /-- Both branches completed. -/
  | confirmed
  /-- Refused before the fork. -/
  | refused
  /-- The timer won and publication settled. -/
  | timedOut
  /-- The finalizer returned. -/
  | cancelled
  /-- The finalizer failed. -/
  | unresolved
  deriving BEq, Lean.ToJson

/-- Enabled observations, in stable order. Terminals have no successors. -/
def edges : Phase → List (Observation × Phase)
  | .request => [(.accept, .parallel), (.refuse, .refused)]
  | .parallel => [(.published, .waiting), (.delivered, .publishing), (.expired, .draining),
                  (.cancel, .cleanup)]
  | .waiting => [(.delivered, .confirmed), (.expired, .timedOut), (.cancel, .cleanup)]
  | .publishing => [(.published, .confirmed), (.cancel, .cleanup)]
  | .draining => [(.published, .timedOut), (.cancel, .cleanup)]
  | .cleanup => [(.cleaned, .cancelled), (.reconcile, .unresolved)]
  | .confirmed | .refused | .timedOut | .cancelled | .unresolved => []

/-- Reference interpreter over already classified and deduplicated observations. -/
def replay (events : List Observation) : Option Phase :=
  events.foldlM (fun p e => (edges p).lookup e) .request

/-- Publication and delivery commute across the all-join. -/
theorem delivery_order :
    replay [.accept, .published, .delivered] = replay [.accept, .delivered, .published] := rfl

/-- A deadline cannot discard an unacknowledged publication. -/
theorem timeout_drains : replay [.accept, .expired] = some .draining := rfl

private def isInteger (field : String) : Shape → Bool
  | .nil => false
  | .field name (.scalar .integer) rest => name == field || isInteger field rest
  | .field _ _ rest => isInteger field rest

private def node (w : IR.Process.Definition) (label : String) :
    Except String (Flow w.result) :=
  match w.continuations.lookup label with
  | some b => pure b
  | none => throw s!"unknown continuation '{label}'"

private def failure (w : IR.Process.Definition) (label : String) : Except String String := do
  let .fail value ← node w label | throw s!"{label}: expected failure exit"
  return value.wire

private def cut (w : IR.Process.Definition) (label : String) : Except String IR.Process.Effect := do
  let .effect instruction ← node w label | throw s!"{label}: expected scheduled instruction"
  return instruction

private def plain (spec : IR.Process.Effect) : Except String Unit := do
  unless (← spec.edges).all (·.output.isNone) do throw "unsupported edge binding"

/-- Transition table for the standalone request adapter. Hosts treat
phase labels as opaque and validate all edges before interpretation. -/
structure Table where
  /-- First phase. -/
  initial : Phase
  /-- Nonterminal phases in topological order. -/
  states : List (Phase × List (Observation × Phase))
  /-- Terminal phases paired with their external outcome tokens. -/
  exits : List (Phase × String)
  deriving Lean.ToJson

/-- Delivery budget for one external operation, including its initial lease. -/
structure EffectPolicy where
  /-- Total leases including the first attempt, from 1 to 64. -/
  maxAttempts : Nat
  /-- Positive delay in milliseconds after the first failed attempt. -/
  initialDelayMs : Nat
  /-- Cap on exponential backoff, at most one day in milliseconds. -/
  maxDelayMs : Nat
  /-- Distinct adapter failure codes that qualify for retry. -/
  retryable : List String
  deriving Lean.ToJson

/-- The only supported receiver protocol recovers the prior result on redelivery. -/
inductive Idempotency where
  /-- Return the original result for a repeated work key. -/
  | reuseResultByKey
  deriving Lean.ToJson

/-- The receiver must deduplicate the stable work key across all attempts.
Cleanup has a separate budget and always carries the accepted receipt. -/
structure EffectPolicies where
  /-- Receiver obligation across delivery attempts. -/
  idempotency : Idempotency
  /-- Retry budget for obtaining the initial decision. -/
  request : EffectPolicy
  /-- Retry budget for publishing the event. -/
  publication : EffectPolicy
  /-- Independent retry budget for undoing accepted work. -/
  compensation : EffectPolicy
  deriving Lean.ToJson

/-- Delay after a transient failure or an expired lease. -/
def EffectPolicy.delay (p : EffectPolicy) (attempt : Nat) : Nat :=
  min p.maxDelayMs (p.initialDelayMs * 2 ^ (attempt - 1))

/-- Validate lease limits, delay bounds and adapter failure codes. -/
def EffectPolicy.check (p : EffectPolicy) : Except String Unit := do
  unless 1 ≤ p.maxAttempts && p.maxAttempts ≤ 64 && 0 < p.initialDelayMs &&
      p.initialDelayMs ≤ p.maxDelayMs && p.maxDelayMs ≤ 86400000 &&
      p.retryable.eraseDups == p.retryable &&
      p.retryable.all (fun code => !code.isEmpty && code.utf8ByteSize ≤ 128 && !code.contains (Char.ofNat 0)) do
    throw "invalid external effect policy"

/-- Adapter-specific schedule derived from a linked process. -/
structure Spec where
  /-- Exact process identity. -/
  workflow : IR.Ref
  /-- Source location for errors. -/
  source : String
  /-- Ordered request fields. -/
  input : Wire.Layout
  /-- External request contract. -/
  request : IR.Ref
  /-- Compensation scope of the request. -/
  scope : String
  /-- Accepted case ID. -/
  accept : String
  /-- Refused case ID. -/
  refuse : String
  /-- Commitment evidence contract. -/
  receipt : IR.Ref
  /-- Event publication contract. -/
  event : IR.Ref
  /-- Awaited interaction contract. -/
  signal : IR.Ref
  /-- Input field containing the absolute deadline. -/
  deadline : String
  /-- Whether delivery wins at the exact deadline. -/
  deliveryFirst : Bool
  /-- Minimum delivery identity retention in milliseconds. -/
  retentionMs : Nat
  /-- Finalizer invoked after cancellation. -/
  cleanup : Child
  /-- Reachable activation graph. -/
  machine : Table
  /-- Explicit delivery policies when provided by the realization. -/
  effects? : Option EffectPolicies := none
  deriving Lean.ToJson

private def table (confirmed refused timedOut : String) (child : Child) : Table :=
  let phases : List Phase := [.request, .parallel, .waiting, .publishing, .draining, .cleanup]
  { initial := .request
    states := phases.map fun p => (p, edges p)
    exits := [(.confirmed, confirmed), (.refused, refused), (.timedOut, timedOut),
              (.cancelled, child.returned), (.unresolved, child.failed)] }

/-- Derive a finite activation table from one request followed by independent
publication and a timed interaction. Reject any policy or data dependency
that the journal adapter cannot implement. The accepted outcome must lead to
the fork and the refused outcome directly to a failure exit. -/
private def project (effects : Option EffectPolicies) (doc : Document) : Except String Json := do
  let w := doc.definition
  let input := w.input
  unless input.fields.isEmpty do throw "schedule adapter does not support refined inputs"
  let some child := w.finalizer | throw "expected an explicit finalizer"
  unless w.durability == .optional do throw "explicit schedule delivery cannot recover durable admissions"
  unless w.recovery == .continueAttempt do throw "expected continueAttempt recovery"
  let .propagate := child.cancellation | throw "detached finalizer unsupported"
  let .effect entry := w.entry | throw "expected a request"
  let .request request payload (some receipt) (some site) [x, y] := entry
    | throw "expected a scoped request with a receipt and two outcomes"
  plain entry
  unless payload.binding == "input" && payload.fields.isEmpty && site.corrects.isNone &&
      site.nestedScope.isNone && x.reply?.isNone && y.reply?.isNone && x.onCancellation.isNone && y.onCancellation.isNone do
    throw "unsupported request bindings or compensation"
  let (yes, no) := match ← node w x.next.target with
    | .fail _ => (y, x)
    | _ => (x, y)
  let refused ← failure w no.next.target
  let fork ← cut w yes.next.target
  let .fork [a, b] limits joinId := fork | throw "expected two scheduled branches"
  plain fork
  let convergence ← cut w joinId
  let .join policy next := convergence | throw "expected a join"
  plain convergence
  Workflow.checkLocal limits policy 2
  unless policy.mode == .all && limits.maximumParallelism >= 2 && a.capacity.isNone && b.capacity.isNone do
    throw "expected an unrestricted two-branch all-join"
  let .done resultValue ← node w next.target | throw "expected successful join exit"
  let left ← cut w a.entry.target
  let right ← cut w b.entry.target
  let (notify, wait) := match left with
    | .emitEvent .. => (left, right)
    | _ => (right, left)
  plain notify
  plain wait
  let .emitEvent event path ack := notify | throw "expected event publication"
  unless path.binding == receipt.name && path.fields.isEmpty && ack.target == joinId do
    throw "event must publish the settled receipt and proceed to the join"
  let .awaitMatch [c, d] retention := wait | throw "expected interaction and timer"
  unless retention == ({retentionMs := retention.retentionMs} : AwaitPolicy) do
    throw "unsupported late, stale or duplicate delivery policy"
  let (incoming, timer) := match c.source with
    | .interaction .. => (c, d)
    | _ => (d, c)
  let .interaction signal binding none none := incoming.source | throw "unsupported interaction"
  let .timer due := timer.source | throw "expected a deadline"
  let [field] := due.fields | throw "expected a direct deadline field"
  unless binding.schema == signal && binding.name != receipt.name && incoming.next.target == joinId &&
      due.binding == "input" && isInteger field input.shape do throw "invalid wait binding or join"
  let timedOut ← failure w timer.next.target
  let deliveryFirst := incoming.priority < timer.priority ||
    (incoming.priority == timer.priority && incoming.id < timer.id)
  let spec : Spec := {
    workflow := doc.target, source := doc.source, input := ← lowerWorkflowInput input.shape
    request, scope := site.scope, accept := yes.caseId, refuse := no.caseId, receipt := receipt.schema
    event, signal, deadline := field, deliveryFirst, retentionMs := retention.retentionMs
    effects? := effects, cleanup := child, machine := table resultValue.wire refused timedOut child }
  return toJson spec

/-- Link once and project the admitted process IR into a schedule. -/
def compile (w : Workflow input result) : Except String Json :=
  w.lowerStandalone >>= project none

/-- Pin retry rules with the exact request, event and cleanup contracts. -/
def compileEffects (w : Workflow input result) (p : EffectPolicies) : Except String Json := do
  for policy in [p.request, p.publication, p.compensation] do policy.check
  project (some p) (← w.lowerStandalone)

end Cohesive.Portable.Schedule
