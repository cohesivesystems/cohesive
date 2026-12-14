import Cohesive.Portable

open Cohesive Cohesive.Portable
open scoped Cohesive.WorkflowSyntax
namespace Shipping

/-- Terminal domain outcomes. Finalizer results come from the child contract. -/
def Result := enum "shipping/result" 1 {
  confirmed => "Confirmed", refused => "Refused", expired => "Expired"
}

/-- Carrier contract accepting the entire workflow input. -/
def shipment : IR.Process.Ref := ⟨"shipping/request", 1⟩
/-- Correlated delivery notice. The scheduler uses its occurrence only. -/
def delivered : IR.Process.Ref := ⟨"shipping/delivered", 1⟩
/-- Opaque receipt returned by the carrier and forwarded by the notification. -/
def tracking : IR.Process.Binding := ⟨"tracking", ⟨"shipping/receipt", 1⟩⟩
/-- Child responsible for resolving a cancelled shipment. -/
def cleanup : IR.Process.Child where
  process := ⟨"shipping/cancel", 1⟩
  contract := ⟨"shipping/cancellation", 1⟩
  returned := "cancelled"
  failed := "reconcile"

/-- Wait for delivery and publish the notification independently. A deadline or
refusal takes an explicit failure edge. Both successful paths must arrive. -/
def ship := workflow "shipping/ship" 1 {
  input (shape { order : text, dueAt : integer })
  returns Result

  effect (.request shipment {} (some tracking) (some { scope := "shipment" }) [
    { caseId := "accepted", next := { target := "start" } },
    { caseId := "refused", next := { target := "rejected" } } ])
  resume start {
    effect (.fork [
      { id := "notify", entry := { target := "notifyCarrier" } },
      { id := "confirm", entry := { target := "awaitDelivery" } }
    ] ⟨2, 2, 2, 1, []⟩ "complete")
  }
  resume notifyCarrier {
    effect (.emitEvent ⟨"shipping/started", 1⟩ { binding := "tracking" } { target := "complete" })
  }
  resume awaitDelivery {
    effect (.awaitMatch [
      { id := "delivery", priority := 0,
        source := .interaction delivered ⟨"notice", delivered⟩ none none,
        next := { target := "complete" } },
      { id := "deadline", priority := 1, source := .timer { fields := ["dueAt"] },
        next := { target := "expired" } }
    ] { retentionMs := 86400000 })
  }
  resume complete { effect (.join { mode := .all } { target := "confirmed" }) }
  resume confirmed { return .confirmed }
  resume rejected { fail .refused }
  resume expired { fail .expired }
}

/-- The scheduler must retain the current attempt and drive cleanup after cancellation. -/
def durable : Workflow (shape { order : text, dueAt : integer }) Result :=
  { ship with recovery := .continueAttempt, finalizer := some cleanup }

end Shipping
