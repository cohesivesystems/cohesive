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
               endpoints := [.jsonLines "order" orderSummary] }

#guard scheduled.processModels.isOk
#guard (Schedule.compile durable).isOk
#guard !(Schedule.compile ship).isOk
#guard !(Schedule.compile {durable with finalizer := none}).isOk
#guard Schedule.replay [.accept, .delivered, .expired] == none
#guard Schedule.replay [.accept, .cancel, .published] == none
#guard Schedule.replay [.accept, .cancel, .cleaned] == some .cancelled
#guard !(ship.preflight ("1", 100, ())).isOk

private def isolated := workflow "shipping/isolated" 1 {
  input CheckRequest returns CheckResult
  require exists stockSummary(input.sku) else .unknown
  return .present
  resume loop { effect (.durableCut { target := "loop" }) }
}

private def noOwner := workflow "shipping/orphan" 1 {
  input CheckRequest returns CheckResult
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

-- Check the adapter instruction payloads and continuation cardinalities
-- independently of the shipping graph. No adapter runs during elaboration.
private def instructions : List (IR.Process.Effect × Nat) :=
  let next : IR.Process.Continuation := { target := "next" }
  let key : IR.Process.ValuePath := { fields := ["order"] }
  [ (.invokeTransition ⟨submit.id, submit.revision⟩ key {} next (some tracking), 1),
    (.evaluateRelation ⟨orderSummary.id, orderSummary.revision⟩ key next
      (some { maxAttempts := 2, retryableFailureCodes := ["timeout"] }), 1),
    (.sendSignal delivered key {} next, 1),
    (.reply delivered "delivery" {} next, 1),
    (.invokeProcess cleanup {} .compensation [
      { caseId := cleanup.returned, next }, { caseId := cleanup.failed, next } ], 2),
    (.forEachPartition {
        items := {}, partition := tracking, progress := key, child := cleanup,
        payload := {}, limits := ⟨100, 10, 4, 1, []⟩, failure := .awaitAll } next next, 2),
    (.repeatAcrossActivation {
        continueWhen := {}, progress := key, progressContract := shipment,
        maxOccurrences := 8, maxUnchanged := 2 } next next next next, 4),
    (.cancellationFinalizer cleanup, 0) ]

#guard instructions.all fun (node, n) =>
  (node.edges.toOption.map List.length == some n) && (Lean.toJson node).getObj?.isOk
#guard !({ maxAttempts := 2 } : IR.Process.ReadPolicy).check.isOk
#guard !(({ mode := .requiredCount 3 } : IR.Process.JoinPolicy).check ["a", "b"] ⟨2, 2, 2, 1, []⟩).isOk

end Shipping
