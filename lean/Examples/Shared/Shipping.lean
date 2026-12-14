import Cohesive.Portable

open Cohesive Cohesive.Portable
open scoped Cohesive.WorkflowSyntax
namespace Shipping

/-- Terminal domain outcomes. Finalizer results come from the child contract. -/
def Result := enum "shipping/result" 1 {
  confirmed => "Confirmed", refused => "Refused", expired => "Expired"
}

/-- Carrier request and the receipt passed to the notification. -/
def shipment : Workflow.Request where
  contract := ⟨"shipping/request", 1⟩
  receipt := ⟨"shipping/receipt", 1⟩
  scope := "shipment"
  accepted := "accepted"
  refused := "refused"

/-- Notify downstream consumers with the carrier receipt. -/
def started : IR.Process.Ref := ⟨"shipping/started", 1⟩

/-- A delivery notice correlated with this shipment. -/
def delivered : IR.Process.Ref := ⟨"shipping/delivered", 1⟩

/-- Order identity and the absolute delivery deadline in milliseconds. -/
def ShippingRequest := shape { order : text, dueAt : integer }

/-- Confirm once the notification is published and delivery arrives by the deadline. -/
def ship : Workflow ShippingRequest Result :=
  workflow "shipping/ship" 1 fun request => do
    let tracking ← request shipment else fail .refused
    parallel all {
      notify := emit started tracking,
      confirm := await delivered until request.dueAt retainMs 86400000 else fail .expired
    }
    return .confirmed

/-- Child responsible for resolving a cancelled shipment. -/
def cleanup : IR.Process.Child where
  process := ⟨"shipping/cancel", 1⟩
  contract := ⟨"shipping/cancellation", 1⟩
  returned := "cancelled"
  failed := "reconcile"

/-- The scheduler must retain the current attempt and drive cleanup after cancellation. -/
def durable :=
  { ship with recovery := .continueAttempt, finalizer := some cleanup }

end Shipping
