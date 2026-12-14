import Cohesive.Portable
import Examples.Shared.Picking
import Examples.Shared.Queries

open Cohesive Cohesive.Portable
open scoped Cohesive.WorkflowSyntax

namespace Fulfillment

def DemandStatus := enum "fulfillment/demand-status" 1 {
  present => "Present", absent => "Absent"
}

/-- An empty bag follows the rejection edge. A failed read aborts the workflow. -/
def checkDemand : Workflow DemandFilter DemandStatus :=
  workflow "fulfillment/check-demand" 1 fun request => do
    require exists demand { orderId := request.orderId, minimum := request.minimum } else .absent
    return .present

/-- Independent statement snapshots. Both the order and qualifying demand
must exist. This observes two queries without granting a reservation. -/
def checkOrder : Workflow DemandFilter DemandStatus :=
  workflow "fulfillment/check-order" 1 fun request => {
    parallel all limit 2 {
      order := { exists coverage { orderId := request.orderId, minimum := 0 } }
      units := { exists demand { orderId := request.orderId, minimum := request.minimum } }
    } else return .absent
    return .present
  }

def Review := enum "fulfillment/review" 1 {
  absent => "Absent", multiple => "Multiple", bulk => "Bulk", standard => "Standard"
}

/-- Zero, one and many groups have distinct semantics. Only the singleton
branch reads the group total. -/
def review : Workflow DemandFilter Review :=
  workflow "fulfillment/review" 1 fun request => do
    let lines ← fetch demand { orderId := request.orderId, minimum := request.minimum }
    let line ← require one lines
      empty .absent
      many .multiple
    require line.units <= 4 else .bulk
    return .standard

def PickingResult := enum "fulfillment/picking-result" 1 {
  empty => "Empty", oversized => "Oversized", unavailable => "Unavailable", assigned => "Assigned"
}

def PickingRequest := shape { orderId : text, capacity : integer }

/-- Read once. Check every group against the request before starting the
assignment pass. Each batch admits up to four distinct SKUs. A rejection
leaves successful assignments in the same batch intact. -/
def planPicks : Workflow PickingRequest PickingResult :=
  workflow "fulfillment/plan-picks" 1 fun request => do
    let lines ← fetch demand { orderId := request.orderId, minimum := 0 }
    require nonempty lines else .empty

    for line in lines do
      require line.units <= request.capacity else .oversized

    parallel for line in lines limit 4 do
      require call assign(line.sku) { orderId := request.orderId, units := line.units } else .unavailable
    return .assigned

def PackingResult := enum "fulfillment/packing-result" 1 {
  empty => "Empty", unavailable => "Unavailable", packed => "Packed"
}

/-- Pack reservations in source order for each SKU. Different slots can
advance together. A rejected line leaves earlier packing commits in place. -/
def packOrder : Workflow PickingRequest PackingResult :=
  workflow "fulfillment/pack-order" 1 fun request => do
    let lines ← fetch reservations { orderId := request.orderId, minimum := 0 }
    require nonempty lines else .empty
    parallel for line in lines partition by line.sku limit 2 do
      require call packLine(line.sku) {
        orderId := request.orderId, units := line.quantity, capacity := request.capacity
      } else .unavailable
    return .packed

def reads : Application where
  id := "fulfillment/queries"
  revision := 1
  partition := "west"
  repository := .atomicEntity
  entities := [picks]
  queries := [coverage, demand, reservations]
  workflows := [checkDemand, checkOrder, review, planPicks, packOrder]
  endpoints := [
    .query "coverage" "/orders/coverage" coverage,
    .query "demand" "/orders/demand" demand,
    .post "packOrder" "/orders/pack" packOrder, .jsonLines "packOrder" packOrder,
    .post "planPicks" "/orders/pick" planPicks,
    .get "pick" "/picks/{id}" pickSummary,
    .jsonLines "review" review, .jsonLines "planPicks" planPicks, .jsonLines "pick" pickSummary,
    .post "review" "/orders/review" review,
    .post "checkDemand" "/orders/check" checkDemand,
    .post "checkOrder" "/orders/check-both" checkOrder,
    .jsonLines "coverage" coverage, .jsonLines "checkDemand" checkDemand ]

#guard reads.checkLinks.isOk

end Fulfillment

def main : IO Unit := Fulfillment.reads.exportVerified
