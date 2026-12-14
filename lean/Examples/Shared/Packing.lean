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

end Fulfillment
