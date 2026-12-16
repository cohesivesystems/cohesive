import Examples.Shared.LocalInfra

open Cohesive.Infra Cohesive.Realization Benchmark

def inventoryAccount : Offer where
  provider := ⟨"cosmos/local", 1⟩
  connection := "inventory"
  provides := [.conditionalReceipt, .retainedReceipts, .boundedRead]

def mixed := realize service { localInfra with
  id := "fulfillment/mixed"
  cosmos? := some (place InventoryItem inventoryAccount "inventory" "stock"
    independentReads (rows := 1000) (bytes := 1048576)) }

def main : IO Unit := mixed.exportVerified
