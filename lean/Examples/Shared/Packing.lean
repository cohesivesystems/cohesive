import Cohesive.Portable
import Examples.Shared.Picking
import Examples.Shared.Queries

open Cohesive Cohesive.Portable
open scoped Cohesive.WorkflowSyntax

namespace Fulfillment

def PickingRequest := shape { orderId : text, capacity : integer }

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

def ReservationInput := shape { sku : text, orderId : text, units : integer, capacity : integer }

def ReservationResult := enum "fulfillment/reservation-result" 1 {
  packed => "Packed", declined => "Declined"
}

/-- A finite child owns its input and terminal decision. The parent supplies
the scheduling key but cannot supply the child's reply. -/
def packReservation : Workflow ReservationInput ReservationResult :=
  let child : Workflow ReservationInput ReservationResult :=
    workflow "fulfillment/pack-reservation" 1 fun item => do
      require call packLine(item.sku) {
        orderId := item.orderId, units := item.units, capacity := item.capacity
      } else .declined
      return .packed
  { child with recovery := .continueAttempt }

/-- One child per occurrence, even for identical reservations. -/
def packByChild : Workflow PickingRequest PackingResult :=
  workflow "fulfillment/pack-by-child" 1 fun request => do
    let lines ← fetch reservations { orderId := request.orderId, minimum := 0 }
    require nonempty lines else .empty
    parallel for line in lines partition by line.sku limit 2 do
      require child packReservation {
        sku := line.sku, orderId := request.orderId, units := line.quantity, capacity := request.capacity
      } returns .packed else .unavailable
    return .packed

end Fulfillment
