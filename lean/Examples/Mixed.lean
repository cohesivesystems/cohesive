import Examples.Shared.LocalInfra

open scoped Cohesive.ExpressionSyntax
open Cohesive.Infra Cohesive.Realization Benchmark

def stockAccount : Resource := .cosmos {
  offer := {
    provider := ⟨"cosmos/local", 1⟩
    connection := "inventory"
    provides := [.conditionalReceipt, .retainedReceipts, .boundedRead] }
  database := "inventory"
  container := "stock"
  rows := 1000
  bytes := 1048576 }

def mixed := realize service { localInfra with
  id := "fulfillment/mixed"
  resources := [.postgres database, stockAccount]
  placements := [
    store Order (.postgres database),
    store InventoryItem stockAccount
      (partitionBy := .field (path% partition))
      (independent := independentReads),
    store Reservation (.postgres database)] }

def main : IO Unit := mixed.exportVerified
