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

/-- Select only the public stock fields. The binding supplies the partition
used to look up a row and keeps it out of the response. -/
def availableStock := query InventoryItem "inventory/available" 1 {
  select { sku := entity.sku, available := entity.available }
}

def inventoryRead : Get InventoryItem where
  query := availableStock
  partition := "west"
  path := "/inventory/{id}"

def inventory : SingleOperation InventoryItem.schema AdjustStock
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
  get := some inventoryRead
  repository := .atomicEntity
  seeds := [("sku1", "west", 5, ()), ("sku1", "east", maxStock, ())]

def reserve := StockChange.member "reserve"
def release := StockChange.member "release"

private def observed (rows : List (Record InventoryItem.schema.shape)) (id : String) : Lean.Json :=
  Lean.toJson ((inventoryRead.eval rows id).map (encode inventoryRead.query.result))

/-- Replay an ordered command trace, retaining the previous snapshot on rejection. -/
def main (args : List String) : IO Unit := do
  if args == ["reads"] then
    for id in ["sku1", "missing"] do
      IO.println (observed inventory.seeds id).compress
  else if args == ["fixtures"] then
    let mut rows := inventory.seeds
    for seed in inventory.seeds do
      let mut row := seed
      for (change, qty) in [(reserve, 2), (release, 2), (reserve, 6), (reserve, 0),
          (release, -1), (reserve, Int32.minValue.toInt), (release, maxStock),
          (reserve, maxStock), (reserve, 5), (reserve, 1), (release, maxStock),
          (release, 1), (reserve, maxStock), (release, 5)] do
        let cmd : Record AdjustStock.shape := (change, qty, ())
        let decision := fixture inventory row cmd
        if let .ok result := inventory.action.decide row cmd then
          rows := rows.map fun r => if InventoryItem.key r == InventoryItem.key row then result.after else r
          row := result.after
        IO.println (decision.setObjVal! "read" (observed rows (InventoryItem.key row).id)).compress
  else
    exportVerified inventory
