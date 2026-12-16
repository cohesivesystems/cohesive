import Examples.Benchmark
import Cohesive.Deployment

/-! Operator-owned local environment for the public fulfillment benchmark. -/
namespace Benchmark
open Cohesive Cohesive.Infra Cohesive.Storage
open scoped Cohesive.RelationSyntax

/-- The public fixture omits the compensation marker and the logical scope. -/
abbrev ReservationInput := shape { id : text, orderId : text, sku : text, quantity : integer }

/-- A fixture line always starts active. Its identity and references come from the row. -/
def initialLine : Mapping ReservationInput (importShape Reservation) := mapping {
  id := source.id, orderId := source.orderId, sku := source.sku,
  quantity := source.quantity, released := false
}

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
    seedFrom "reservations" Reservation initialLine]
  entities := .optimistic
  processes := .hostLocal
  admission := {
    capacity := 1000
    acceptLoss? := some {
      owner := "fulfillment benchmark"
      reason := "The harness recreates the database and starts a fresh run after a host failure." } }

end Benchmark
