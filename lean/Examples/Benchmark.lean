import Examples.Shared.Store
import Examples.Availability

/-! Order fulfillment in a fixed local scope. The host supplies admission identity,
receipt storage and the public HTTP envelopes. All business branches live here. -/
open Cohesive Cohesive.Portable
open scoped Cohesive.Entity Cohesive.ExpressionSyntax Cohesive.TransitionSyntax Cohesive.WorkflowSyntax

namespace Benchmark

def Request := shape { orderId : text, sku : text, quantity : integer }
def Outcome := enum "fulfillment/outcome" 1 {
  reserved => "ReservedAndSubmitted", missing => "OrderMissing",
  conflict => "ReservationConflict", unknown => "InventoryMissing",
  invalid => "InvalidQuantity", insufficient => "InsufficientStock",
  rejected => "OrderRejected", failed => "ExecutionFailed"
}

-- Signed input is intentional. Nonpositive quantities are domain rejections
-- after the existence checks, so they must survive request admission.
abbrev Quantity : Refinement where
  id := "fulfillment/quantity"
  revision := 1
  code := "quantity.range"
  message := "Expected a signed 32-bit quantity."
  bounds := .range Int32.minValue.toInt maxUnits

open scoped Cohesive.Schema in
def Adjustment := schema { quantity : Quantity }

def takeStock : Transition InventoryItem Adjustment ReserveResult :=
  transition "fulfillment/reserve" 1 fun item cmd => do
    require 1 <= cmd.quantity && cmd.quantity <= item.available else .insufficient
    set available := item.available - cmd.quantity
    return .reserved

def putBack : Transition InventoryItem Adjustment ReleaseResult :=
  transition "fulfillment/release" 1 fun item cmd => do
    require 1 <= cmd.quantity && item.available <= maxUnits - cmd.quantity else .overflow
    set available := item.available + cmd.quantity
    return .released

def inventory := entityModule InventoryItem {
  invariant := stock.invariant
  transitions := [takeStock, putBack]
  queries := [stockSummary]
}

def Created := enum "fulfillment/created" 1 { created => "Created", invalid => "InvalidQuantity" }

-- The PostgreSQL binding supplies a vacant candidate only on an absent key.
-- Its placeholder values are overwritten before the insert, never persisted.
def initial : IR.Create Reservation where
  id := "fulfillment/initial"
  revision := 1
  initial := row{ id := "", partition := "local", orderId := "pending",
                  sku := "pending", quantity := 1, released := false }

def recordLine : Transition Reservation Request Created :=
  transition "fulfillment/record" 1 fun _ input => do
    require 1 <= input.quantity && input.quantity <= maxUnits else .invalid
    set orderId := input.orderId
    set sku := input.sku
    set quantity := input.quantity
    return .created

def byId := query Reservation "fulfillment/by-id" 1 {
  select { id := entity.id }
}

/-- Resolve both keys inside the reservation's own partition. -/
def reservations := entityModule Reservation references [reservationOrder, reservationItem] {
  invariant := transitionExpr% 1 <= entity.quantity && entity.quantity <= maxUnits
  transitions := [recordLine]
  queries := [byId]
  creates := [initial]
}

open scoped Cohesive.RelationSyntax

def matchingPlan := relation Fulfillment.sources fun p : Request => {
  from r in Reservation
  where r.id == p.orderId && r.orderId == p.orderId && r.sku == p.sku && r.quantity == p.quantity
  select { id := r.id }
}

def Key := shape { orderId : text }

def submittedPlan := relation Fulfillment.sources fun p : Key => {
  from o in Order where o.id == p.orderId && o.status == .submitted
  select { id := o.id }
}

def lines := relation Fulfillment.sources fun p : Key => {
  from r in Reservation where r.orderId == p.orderId
  leftJoin i in InventoryItem on r.sku == i.sku
  select { id := r.id, sku := r.sku, quantity := r.quantity }
  optional stock { available := i.available }
}

def detailsPlan := relation Fulfillment.sources fun p : Key => {
  from o in Order where o.id == p.orderId
  with reservations := collect lines { orderId := o.id }
  select { id := o.id, status := o.status, reservations := o.reservations }
}

def matching := CatalogQuery.mk "fulfillment/matching" 1 location% matchingPlan
def submitted := CatalogQuery.mk "fulfillment/submitted" 1 location% submittedPlan
def details := CatalogQuery.mk "fulfillment/details" 1 location% detailsPlan

/-- A failed compensation is an execution failure. A confirmed rejection
only returns OrderRejected once the release has committed. -/
def fulfill : Workflow Request Outcome :=
  workflow "fulfillment/submit" 1 fun input => do
    require exists orderSummary(input.orderId) else .missing
    require exists byId(input.orderId) else do
      require exists stockSummary(input.sku) else .unknown
      require 1 <= input.quantity else .invalid
      require call takeStock(input.sku) { quantity := input.quantity } else .insufficient
      require call submit(input.orderId) {} else do
        require call putBack(input.sku) { quantity := input.quantity } else .failed
        return .rejected
      require call recordLine(input.orderId) {
        orderId := input.orderId, sku := input.sku, quantity := input.quantity
      } else .failed
      return .reserved
    require exists matching {
      orderId := input.orderId, sku := input.sku, quantity := input.quantity
    } else .conflict
    require exists submitted { orderId := input.orderId } else .conflict
    return .reserved

/-- Named methods are local bindings for the example host. Only its HTTP
adapter is public. No caller can invoke the initializer or set a partition. -/
def service : Application where
  id := "fulfillment/service"
  revision := 1
  partition := "local"
  repository := .atomicEntity
  entities := [orders, inventory, reservations]
  queries := [matching, submitted, details]
  workflows := [fulfill]
  endpoints := [
    .jsonLines "draft" draft, .jsonLines "order" orderSummary,
    .jsonLines "submit" submit, .jsonLines "stock" stockSummary,
    .jsonLines "details" details, .jsonLines "fulfill" fulfill,
    .jsonLines "record" recordLine, .jsonLines "initial" initial,
    .jsonLines "reservation" byId ]

#guard service.checkLinks.isOk

end Benchmark

def main : IO Unit := Benchmark.service.exportVerified
