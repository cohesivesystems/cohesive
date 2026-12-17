import Examples.Shared.LocalInfra

/-! Inventory authority shared by the single-item and partitioned examples. -/
namespace Benchmark
open Cohesive Cohesive.Infra
open scoped Cohesive.ExpressionSyntax

/-- One named Cosmos emulator container for the inventory root and its receipts. -/
def stockAccount : Resource := .cosmos {
  offer := {
    provider := ⟨"cosmos/local", 1⟩
    connection := "inventory"
    provides := [.conditionalReceipt, .retainedReceipts, .boundedRead] }
  database := "inventory"
  container := "stock"
  rows := 1000
  bytes := 1048576 }

/-- Change only physical placement. All three roots remain in the same logical scope. -/
def partitioned (name : String) (inventoryKey : Storage.Partition InventoryItem.schema.shape) :=
  realize service { localInfra with
    id := name
    resources := [.postgres database, stockAccount]
    placements := [
      store Order (.postgres database) (partitionBy := .field (path% id)),
      store InventoryItem stockAccount (partitionBy := inventoryKey) (independent := independentReads),
      store Reservation (.postgres database)
        (partitionBy := .pair (.field (path% partition)) (.field (path% id)))] }

end Benchmark
