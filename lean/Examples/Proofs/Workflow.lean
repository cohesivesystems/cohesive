import Cohesive.Portable.Schedule
import Examples.Store
import Examples.Shared.Shipping

/-!
# Scheduled process authoring and inspection

A scheduler must persist the request, wait and join state. This example is
checked by the linker and intentionally excluded from the local Store host.
-/
open Cohesive Cohesive.Portable
open scoped Cohesive.WorkflowSyntax
namespace Shipping

/-- Recovery and cancellation belong to the process, independently of HTTP. -/
def scheduled : Application :=
  { store with workflows := [durable],
               apis := [{ endpoints := [.jsonLines "order" orderSummary] }] }

-- Independent local branches retain their authored names and task positions.
#guard store.interactions.toOption.any fun g =>
  (g.outgoing (.workflow ready)).map (·.path) == [[.branch "order" 0], [.branch "stock" 0]].toArray

#guard scheduled.processModels.isOk
#guard (Schedule.compile durable).isOk
#guard !(Schedule.compile ship).isOk
#guard !(Schedule.compile {durable with finalizer := none}).isOk
#guard Schedule.replay [.accept, .delivered, .expired] == none
#guard Schedule.replay [.accept, .cancel, .published] == none
#guard Schedule.replay [.accept, .cancel, .cleaned] == some .cancelled
#guard !(ship.preflight ("1", 100, ())).isOk


-- Compare the previous inline declaration with the typed signature. Renaming
-- the input and receipt, using a helper and reordering siblings preserve the graph.
private def notifyShipment (value : Workflow.Receipt shipment.receipt) :
    Workflow.Script i r Unit := do
  emit started value

private def reordered := workflow "shipping/ship" 1 {
  input (shape { order : text, dueAt : integer })
  returns Result
  do
    let carrierReceipt ← request shipment else fail .refused
    parallel all {
      confirm := await delivered until input.dueAt retainMs 86400000 else fail .expired,
      notify := notifyShipment carrierReceipt
    }
    return .confirmed
}

-- Compare the linked payload directly, including labels and binding paths.
-- The declaration location still participates in the artifact identity.
private def equivalent : Bool :=
  let w := {durable with body := reordered.body, continuations := reordered.continuations}
  let app := {scheduled with workflows := [w]}
  match scheduled.processDefinitions, app.processDefinitions with
  | .ok #[a], .ok #[b] => a.definition == b.definition &&
    a.definition.recovery == .continueAttempt && a.definition.finalizer == some cleanup &&
    !a.definition.continuations.isEmpty && (a.definition.entry matches .effect (.request ..))
  | _, _ => false

#guard equivalent

-- Several statements in a branch produce one chain ending at the shared
-- join. This larger graph is inspectable even outside the executable profile.
private def extended : Workflow ShippingRequest Result :=
  workflow "shipping/extended" 1 fun parcel => do
    let token ← request shipment else fail .refused
    parallel all {
      notify := do
        Workflow.Script.checkpoint
        emit started token,
      confirm := await delivered until parcel.dueAt retainMs 1000 else fail .expired
    }
    return .confirmed

#guard extended.checkStandalone.isOk
#guard !(Schedule.compile {durable with
    body := extended.body, continuations := extended.continuations}).isOk

example : True := by
  fail_if_success
    let _ := workflow "bad" 1 {
      input CheckRequest returns Result
      do
        emit started "tracking"
        return .confirmed
    }
  fail_if_success
    let _ := workflow "bad" 1 {
      input CheckRequest returns Result
      do
        await delivered until input.sku retainMs 1000 else fail .expired
        return .confirmed
    }
  fail_if_success
    let _ := workflow "bad" 1 {
      input CheckRequest returns Result
      do
        let _ ← request shipment else fail .missing
        return .confirmed
    }
  fail_if_success
    let _ := workflow "bad" 1 {
      input CheckRequest returns Result
      do
        parallel all { a := Workflow.Script.checkpoint, a := Workflow.Script.checkpoint }
        return .confirmed
    }
  fail_if_success
    let _ := workflow "bad" 1 {
      input CheckRequest returns Result
      do
        IO.println "no host IO"
        return .confirmed
    }
  trivial

private def isolated := workflow "shipping/isolated" 1 {
  input CheckRequest returns CheckResult
  require exists stockSummary(input.sku) else .unknown
  return .present
  resume loop { effect (.durableCut { target := "loop" }) }
}

private def noOwner : Workflow CheckRequest CheckResult :=
  workflow "shipping/orphan" 1 fun _ => {
    effect (.durableCut { target := "orphan" })
    resume orphan { effect (.join {} { target := "done" }) }
    resume done { return .present }
  }

private def rejectedByLinker (w : Workflow.Packed) (reason : String) : Bool :=
  match ({ scheduled with workflows := [w] } : Application).processModels with
  | .error msg => msg.contains reason
  | .ok _ => false

#guard rejectedByLinker isolated "unreachable continuation"
#guard rejectedByLinker noOwner "join without fork"

/-- Additional effect payloads and continuation counts shared with the
Rust codec tests. No adapter runs during elaboration. -/
def instructions : List (IR.Process.Effect × Nat) :=
  let tracking : IR.Process.Binding := ⟨"tracking", shipment.receipt⟩
  let next : IR.Process.Continuation := { target := "next" }
  let key : IR.Process.ValuePath := { fields := ["order"] }
  [ (.invokeTransition ⟨submit.id, submit.revision⟩ key {} next (some tracking), 1),
    (.evaluateRelation ⟨orderSummary.id, orderSummary.revision⟩ key next
      (some { maxAttempts := 2, retryableFailureCodes := ["timeout"] }), 1),
    (.timer { fields := ["dueAt"] } next, 1),
    (.durableCut next, 1),
    (.sendSignal delivered key {} next, 1),
    (.awaitMatch [
      { id := "notice", priority := 1, next,
        source := .signal ⟨"notice", delivered⟩ [("units", .integer)]
          (some {computed? := some (.expr (.le (.lit 1) (.field {binding := "notice", fields := ["units"]})))}) },
      { id := "expiry", priority := 2, next := { target := "expired" },
        source := .timer {computed? := some (.expr (.add (.field {fields := ["dueAt"]}) (.lit 10)))} }]
      {retentionMs := 1000}, 2),
    (.exchange shipment.contract (some key) [("units", .integer)]
      [("units", .expr (.lit (k := .integer) 3))] 1000 { target := "expired" } [
        { caseId := "sent", next := {next with output := some tracking},
          reply? := some [("number", .text)] },
        { caseId := "refused", next := { target := "no", output := some ⟨"reason", delivered⟩ },
          reply? := some [("retry", .flag)] } ], 3),
    (.reply delivered "delivery" {} next, 1),
    (.completeRecord ⟨delivered, "Done", [("units", .integer)]⟩ none
      [("units", {computed? := some (.expr (.lit (k := .integer) 4))})], 0),
    (.compensationScope "shipping" [
      ⟨"reserve", delivered, shipment.contract, [⟨"east", []⟩, ⟨"west", []⟩], "done",
       ⟨delivered, "reserved", [("id", .text)]⟩, ⟨shipment.contract, "released", [("id", .text)]⟩, some [("child", true)]⟩]
      next next next none, 3),
    (.forkProjected (["east", "west"].map fun id =>
      ⟨⟨id, []⟩, delivered, shipment.contract, tracking, [("number", .text)],
        [("units", {computed? := some (.expr (.lit (k := .integer) 4))})]⟩) .any 1000
      {caseId := "completed", next := {next with output := some tracking},
       reply? := some [("units", .integer)]} next, 2),
    (.forkOwned delivered shipment.contract [⟨"east", []⟩, ⟨"west", []⟩] .all 0
      {caseId := "done", next} next, 2),
    (.invokeOwned delivered shipment.contract ⟨"done", "bad", "stop", "late"⟩ .propagate [] 1000 [
      { caseId := "done", next := {next with output := some ⟨"result", delivered⟩} },
      { caseId := "bad", next := {next with output := some ⟨"error", ⟨"process/childFailure", 1⟩⟩} },
      { caseId := "stop", next }, { caseId := "late", next } ], 4),
    (.invokeProcess cleanup {} .compensation [
      { caseId := cleanup.returned, next }, { caseId := cleanup.failed, next } ], 2),
    (.forEachPartition {
        items := {}, partition := tracking, progress := key, child := cleanup,
        payload := {}, limits := ⟨100, 10, 4, 1, []⟩, failure := .awaitAll } next next, 2),
    (.repeatAcrossActivation {
        continueWhen := {}, progress := key, progressContract := shipment.contract,
        maxOccurrences := 8, maxUnchanged := 2 } next next next next, 4),
    (.cancellationFinalizer cleanup, 0) ]

-- A completed grandchild contributes to its parent. A reversed one cannot
-- be the only receipt at its parent's close.
private def validOwnership (owners : List (String × Bool)) : Bool :=
  let next : IR.Process.Continuation := { target := "next" }
  let step : IR.Process.ReceiptGroup :=
    ⟨"hold", delivered, shipment.contract, [⟨"hold", []⟩], "done",
     ⟨delivered, "reserved", [("id", .text)]⟩,
     ⟨shipment.contract, "released", [("id", .text)]⟩, some owners⟩
  (IR.Process.Effect.compensationScope "shipping" [step] next next next none).edges.isOk

#guard validOwnership [("bundle", true), ("extra", false)]
#guard !validOwnership [("bundle", true), ("extra", true)]
#guard !validOwnership [("bundle", false), ("bundle", false)]
#guard !validOwnership [("shipping", true)]
#guard !validOwnership [("a", false), ("b", false), ("c", false), ("d", false), ("e", false)]

#guard instructions.all fun (node, n) =>
  (node.edges.toOption.map List.length == some n) && (Lean.toJson node).getObj?.isOk
#guard !({ maxAttempts := 2 } : IR.Process.ReadPolicy).check.isOk
#guard !(({ mode := .requiredCount 3 } : IR.Process.JoinPolicy).check ["a", "b"] ⟨2, 2, 2, 1, []⟩).isOk

end Shipping
