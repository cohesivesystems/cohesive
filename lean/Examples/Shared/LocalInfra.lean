import Examples.Benchmark
import Cohesive.Deployment

/-! Operator-owned local environment for the public fulfillment benchmark. -/
namespace Benchmark
open Cohesive.Infra Cohesive.Storage
open scoped Cohesive.ExpressionSyntax

def database : Postgres where
  connection := "primary"
  version := 17
  durability := .synchronous
  isolation := .readCommitted

def localInfra : Infrastructure where
  id := "fulfillment/local"
  revision := 1
  resources := [.postgres database]
  imports := [
    seedFrom "orders" Order,
    seedFrom "inventory" InventoryItem,
    seedFrom "reservations" Reservation [.set (path% released) false]]
  entities := .optimistic
  processes := .hostLocal
  admission := {
    capacity := 1000
    acceptLoss? := some {
      owner := "fulfillment benchmark"
      reason := "The harness recreates the database and starts a fresh run after a host failure." } }

end Benchmark
