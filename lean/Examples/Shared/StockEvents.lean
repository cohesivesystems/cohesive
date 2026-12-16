import Examples.Shared.Store

open Cohesive Cohesive.Portable
open scoped Cohesive.ExpressionSyntax Cohesive.TransitionSyntax

namespace Benchmark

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

def StockReserved := event "fulfillment/stock-reserved" 1 { sku : text, quantity : integer }
def StockDepleted := event "fulfillment/stock-depleted" 1 { sku : text }

/-- Every successful reservation stages a fact. Draining the last unit
also stages a depletion fact, using the same pre-transition observation. -/
def takeStock : Transition InventoryItem Adjustment ReserveResult [StockReserved, StockDepleted] :=
  transition "fulfillment/reserve" 2 fun item cmd => do
    require 1 <= cmd.quantity && cmd.quantity <= item.available else .insufficient
    set available := item.available - cmd.quantity
    publish StockReserved { sku := item.sku, quantity := cmd.quantity }
    if cmd.quantity == item.available then {
      publish StockDepleted { sku := item.sku }
      return .reserved
    } else {
      return .reserved
    }

end Benchmark
