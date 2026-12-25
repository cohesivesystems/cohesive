import Cohesive.Portable
import Examples.Shared.Order
import Examples.Shared.InventoryItem

open Cohesive Cohesive.Portable
open scoped Cohesive.Entity Cohesive.ExpressionSyntax Cohesive.TransitionSyntax Cohesive.WorkflowSyntax

/-- Submit a draft order. The entity key is sufficient to address the order. -/
def submit : Transition Order Shape.nil SubmissionResult :=
  transition "orders/submit" 1 fun order _ => do
    require order.status == .draft else .notDraft
    set status := .submitted
    return .submitted

/-- The create operation supplies the initial status. The repository replaces
the empty ID when it commits a new order in the local partition. -/
def draft : IR.Create Order where
  id := "orders/create"
  revision := 1
  initial := row{ id := "", partition := "local", status := OrderStatus.member "draft" }

/-- Register the shared order summary once. The fulfillment workflow can
check for an order through the same query served by both public adapters.
The schema and operation ownership follow from the Order root. -/
def orders := entityModule Order {
  invariant := .lit true
  transitions := [submit]
  queries := [orderSummary]
  creates := [draft]
}

abbrev maxUnits := Int32.maxValue.toInt

abbrev Units : Refinement where
  id := "store/units"
  revision := 1
  code := "quantity.positive"
  message := "Supply a positive stock quantity."
  bounds := .range 1 maxUnits

open scoped Cohesive.Schema in
def Adjust := schema {
  quantity : Units
}

def ReserveResult := enum "inventory/reservation" 1 {
  reserved => "Reserved", insufficient => "Insufficient"
}

def ReleaseResult := enum "inventory/release-result" 1 {
  released => "Released", overflow => "Overflow"
}

/-- Reserve validated units from the original inventory snapshot. -/
def reserve : Transition InventoryItem Adjust ReserveResult :=
  transition "inventory/reserve" 1 fun entity cmd => do
    require cmd.quantity <= entity.available else .insufficient
    set available := entity.available - cmd.quantity
    return .reserved

/-- Compensate a reservation within capacity. Only the workflow exposes this action. -/
def release : Transition InventoryItem Adjust ReleaseResult :=
  transition "inventory/release" 1 fun item adjustment => do
    require item.available <= maxUnits - adjustment.quantity else .overflow
    set available := item.available + adjustment.quantity
    return .released

def stockSummary := query InventoryItem "inventory/summary" 1 {
  select {
    sku := entity.sku
    available := entity.available
  }
}

def stock := entityModule InventoryItem {
  invariant := transitionExpr% 0 <= entity.available && entity.available <= maxUnits
  seeds := [row{ sku := "sku1", partition := "local", available := 5 }]
  transitions := [reserve, release]
  queries := [stockSummary]
}
