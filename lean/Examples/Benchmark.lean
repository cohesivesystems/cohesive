import Examples.Shared.StockEvents
import Examples.Availability
import Cohesive.Realization
/-! Order fulfillment in a fixed local scope. The application owns the admission
contract. The host supplies operation IDs, receipt storage and scheduling. -/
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

-- Supply a candidate only for an absent key in the application's partition.
-- Its placeholder values are overwritten before the insert, never persisted.
def initial : IR.Create Reservation where
  id := "fulfillment/initial"
  revision := 1
  initial := row{ id := "", partition := "local", orderId := "pending",
                  sku := "pending", quantity := 1, released := false }

def recordLine : Transition Reservation Request Created :=
  createIfAbsent initial <| transition "fulfillment/record" 2 fun _ input => do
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
  workflow "fulfillment/submit" 2 fun input => do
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

/-- Public entity routes. The POST result uses this commit's snapshot even
when a subsequent workflow step has already changed the order. -/
def entityApi : Api where
  name := "entities"
  endpoints := [
    .post "draft" "/orders" draft,
    .get "order" "/orders/{id}" orderSummary,
    .get "stock" "/inventory/{id}" stockSummary,
    .action "submit" "/orders/{id}/submit" submit (.fixed ())
      (respond { submitted => 200, notDraft => 409 }) orderSummary .code ]

/-- Shared public fields. Missing inventory fails the projection. -/
def reservationLine (idLabel : String) :=
  projection lines fun line => {
    [idLabel] := line.id
    sku := line.sku
    quantity := line.quantity
    availableStock := line.stock!.available
  }

def orderDetails :=
  view details fun order => {
    id := order.id
    status := order.status
    reservations := for line in order.reservations orderBy line.id =>
      reservationLine "id" line
  }

def availability :=
  view details fun order =>
    for line in order.reservations orderBy line.id =>
      reservationLine "reservationId" line

def viewApi : Api where
  name := "orders"
  defaults := { viewLimits := { maxRows := 1000, maxBytes := 1_000_000 } }
  endpoints := [
    .view "details" "/orders/{id}/details" orderDetails,
    .view "availability" "/orders/{id}/availability" availability ]

/-- Public workflow admission and polling share the selected workflow revision.
A failed compensation is an execution failure, never a published domain outcome. -/
def workflowApi (process : Workflow Request Outcome) : Api where
  name := "workflow"
  endpoints := [
    .asyncWorkflow "fulfill" "/fulfillment" process {
      identity := "requestId"
      pollName := "poll"
      pollPath := "/fulfillment/results/{id}"
      status := fun outcome =>
        if outcome == Outcome.member "failed" then none
        else if outcome == Outcome.member "reserved" then some "Submitted"
        else some "Rejected"
    } ]

/-- JSON Lines methods for offline seeding and direct adapter tests.
HTTP dispatch resolves typed targets independently of these names. -/
def localApi (process : Workflow Request Outcome) : Api where
  name := "local"
  endpoints := [
    .jsonLines "draft" draft,
    .jsonLines "order" orderSummary,
    .jsonLines "submit" submit,
    .jsonLines "stock" stockSummary,
    .jsonLines "fulfill" process,
    .jsonLines "reservation" byId ]

/-- Both transports bind the exact workflow registered by this application. -/
def serviceFor (revision : Nat) (process : Workflow Request Outcome) : Application where
  id := "fulfillment/service"
  revision := revision
  partition := "local"
  repository := .durableReceipts
  entities := [orders, inventory, reservations]
  queries := [matching, submitted, details]
  workflows := [process]
  apis := [entityApi, viewApi, workflowApi process, localApi process]

def service := serviceFor 17 fulfill

/-- Same business steps, with durable acceptance as part of the workflow contract. -/
def durableFulfill : Workflow Request Outcome :=
  { fulfill with revision := 3, durability := .required }

def durableService := serviceFor 18 durableFulfill

#guard service.checkLinks.isOk
#guard service.lower.toOption.any (·.requirements.contains .«http-admission»)

private def checkView (path : String) (v : OrderedView details)
    (limits : ViewLimits := {}) :=
  ({ service with apis := [entityApi, { endpoints := [.view "test" path v limits] }] } : Application).checkLinks

#guard !(checkView "/bad" orderDetails).isOk
#guard !(checkView "/orders/{id}" orderDetails).isOk
#guard !(checkView "/test/{id}" { availability with columns := ⟨[]⟩ }).isOk
#guard !(checkView "/test/{id}" { availability with columns := reservationLine "sku" }).isOk
#guard !(checkView "/test/{id}" orderDetails { maxBytes := 0 }).isOk
#guard !(checkView "/test/{id}" orderDetails { maxRows := 0 }).isOk
#guard !(checkView "/test/{id}" { orderDetails with
  parent := some ("reservations", projection details fun o => { reservations := o.id }) }).isOk

private def probe (identity path : String) :=
  ({ service with apis := [entityApi, { endpoints := [
    .asyncWorkflow "start" "/start" fulfill {
      identity, pollName := "result", pollPath := path, status := fun _ => some "Done" }] }] }
    : Application).checkLinks

#guard (probe "key" "/jobs/{id}").isOk
#guard !({ service with apis := [workflowApi fulfill,
    { name := "local", endpoints := [.jsonLines "http:fulfill" fulfill] }] }
  : Application).checkLinks.isOk
#guard !(probe "sku" "/jobs/{id}").isOk
#guard !(probe "key" "/jobs").isOk
#guard !(probe "key" "/orders/{id}").isOk
#guard !(probe "key" "/jobs/../{id}").isOk
#guard !({ service with apis := [workflowApi durableFulfill] } : Application).checkLinks.isOk

-- None of these probes publish an inventory write route. Exercise the
-- linker on a separately assembled API including the command refinement.
private def checkAction (input : HttpInput Adjustment)
    (codes : ClosedResponses ReserveResult := respond { reserved => 200, insufficient => 409 }) :=
  ({ service with apis := [{ endpoints := [
    .action "take" "/inventory/{id}/take" takeStock input
      codes stockSummary .problem] }] }
    : Application).checkLinks

#guard (checkAction .json).isOk
#guard (checkAction (.fixed row{ quantity := 2 })).isOk
#guard !(checkAction (.fixed row{ quantity := maxUnits + 1 })).isOk
#guard !(checkAction .json (respond { reserved => 200, insufficient => 200 })).isOk
#guard !({ service with apis := [entityApi, { entityApi with name := "copy" }] } : Application).checkLinks.isOk
#guard durableService.checkLinks.isOk
#guard durableService.lower.toOption.any fun model =>
  model.requirements.contains .«durable-workflows» &&
    model.workflows[0]?.any (·.definition.recovery == .continueAttempt)
#guard !(service.lower.toOption.any (·.requirements.contains .«durable-workflows»))
-- Keep the same linked attempt policy to isolate a mismatch in lifetime alone.
#guard !({ durableService with workflows := [
  .pack { durableFulfill with durability := .optional, recovery := .continueAttempt }] }
  : Application).checkLinks.isOk

/-- Only the display query may combine independently observed order and stock data.
The workflow guards require a single source. -/
def independentReads := [Realization.independent details]

end Benchmark
