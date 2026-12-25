import Examples.Benchmark
import Cohesive.Deployment

/-! Operator-owned local environment for the public fulfillment benchmark. -/
namespace Benchmark
open Cohesive Cohesive.Infra Cohesive.Storage
open scoped Cohesive.RelationSyntax

/-- The public fixture omits the compensation marker and the logical scope. -/
abbrev ReservationInput := shape { id : text, orderId : text, sku : text, quantity : integer }

/-- Only the line source omits an entity field. All imported reservations
start active. The application supplies the scope for every root. -/
def fulfillmentImport := dataImport {
  sources {
    orders : collection (importShape Order)
    inventory : collection (importShape InventoryItem)
    reservations : collection ReservationInput
  }

  seed Order from orders
  seed InventoryItem from inventory
  seed Reservation from reservations as line {
    id := line.id
    orderId := line.orderId
    sku := line.sku
    quantity := line.quantity
    released := false
  }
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
  imports := fulfillmentImport
  entities := .optimistic
  processes := .hostLocal
  admission := {
    capacity := 1000
    acceptLoss? := some {
      owner := "fulfillment benchmark"
      reason := "The harness recreates the database and starts a fresh run after a host failure." } }

end Benchmark
