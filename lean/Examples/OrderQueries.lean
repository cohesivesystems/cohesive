import Cohesive.Portable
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

def reads : Application where
  id := "fulfillment/queries"
  revision := 1
  partition := "west"
  repository := .atomicEntity
  queries := [coverage, demand]
  workflows := [checkDemand, checkOrder]
  endpoints := [
    .query "coverage" "/orders/coverage" coverage,
    .query "demand" "/orders/demand" demand,
    .post "checkDemand" "/orders/check" checkDemand,
    .post "checkOrder" "/orders/check-both" checkOrder,
    .jsonLines "coverage" coverage, .jsonLines "checkDemand" checkDemand ]

#guard reads.checkLinks.isOk

end Fulfillment

def main : IO Unit := Fulfillment.reads.exportVerified
