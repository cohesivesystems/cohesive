import Cohesive.Portable
import Examples.Shared.InventoryItem

open Cohesive Cohesive.Portable
open scoped Cohesive.TransitionSyntax Cohesive.Schema Cohesive.ExpressionSyntax

-- Aspire-first uses signed 32-bit stock quantities. Positivity is a business guard.
abbrev maxStock := Int32.maxValue.toInt
abbrev StockQuantity : Refinement where
  id := "inventory/quantity"
  revision := 1
  code := "quantity.int32"
  message := "Use a signed 32-bit integer."
  bounds := .range Int32.minValue.toInt maxStock

def StockChange := enum "inventory/change" 1 {
  reserve => "Reserve", release => "Release"
}
def StockOutcome := enum "inventory/outcome" 1 {
  reserved => "Reserved", released => "Released", invalidQuantity => "InvalidQuantity",
  insufficientStock => "InsufficientStock", capacityExceeded => "CapacityExceeded"
}
def AdjustStock := schema { change : enumeration StockChange, quantity : StockQuantity }
def StockChanged := shape {
  partition : text, sku : text, change : enumeration StockChange, quantity : integer
}

def availableStock : IR.PointRead InventoryItem where
  id := "inventory/available"
  revision := 1
  result := shape { sku : text, available : integer }
  project := .cons (path% sku) (.cons (path% available) .nil)

def inventory : Application InventoryItem.schema AdjustStock
    (object StockChanged) (enumeration StockOutcome) where
  entity := .declared InventoryItem
  operation := "AdjustStock"
  source := location%
  action := transition {
    require 1 <= cmd.quantity else .invalidQuantity;
    require cmd.change == .release || cmd.quantity <= entity.available else .insufficientStock;
    require cmd.change == .reserve || cmd.quantity <= expr(.lit maxStock) - entity.available else .capacityExceeded;
    emit { partition := entity.partition, sku := entity.sku, change := cmd.change, quantity := cmd.quantity };
    if cmd.change == .reserve then {
      set available := entity.available - cmd.quantity;
      return .reserved
    } else {
      set available := entity.available + cmd.quantity;
      return .released
    }
  }
  invariant := transitionExpr% 0 <= entity.available && entity.available <= expr(.lit maxStock)
  post := ⟨"/partitions/{partition}/inventory/{id}/adjust",
    respond { reserved => 200, released => 200, invalidQuantity => 422,
              insufficientStock => 409, capacityExceeded => 409 }⟩
  get := some ⟨availableStock, "west", "/inventory/{id}"⟩
  repository := .atomicEntity
  seeds := [("sku1", "west", 5, ()), ("sku1", "east", maxStock, ())]

def reserve := StockChange.member "reserve"
def release := StockChange.member "release"

/-- Replay an ordered command trace, retaining the previous snapshot on rejection. -/
def main (args : List String) : IO Unit := do
  if args == ["reads"] then
    for id in ["sku1", "missing"] do
      let result := availableStock.eval inventory.seeds ⟨"west", id⟩
      IO.println (Lean.toJson (result.map (encode availableStock.result))).compress
  else if args == ["fixtures"] then
    for seed in inventory.seeds do
      let mut row := seed
      for (change, qty) in [(reserve, 2), (release, 2), (reserve, 6), (reserve, 0),
          (release, -1), (reserve, Int32.minValue.toInt), (release, maxStock),
          (reserve, maxStock), (reserve, 5), (reserve, 1), (release, maxStock),
          (release, 1), (reserve, maxStock), (release, 5)] do
        let cmd : Record AdjustStock.shape := (change, qty, ())
        IO.println (fixture inventory row cmd).compress
        if let .ok result := inventory.action.decide row cmd then row := result.after
  else
    exportVerified inventory
