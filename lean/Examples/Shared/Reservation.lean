import Examples.Shared.InventoryItem
import Examples.Shared.Order

open Cohesive
open scoped Cohesive.Entity Cohesive.ExpressionSyntax

-- Order and InventoryItem are the same definitions used by the standalone
-- order and stock applications. The reservation stores their local IDs.
-- Resolving a reference below projects a key within this partition.
-- It neither reads those rows nor changes their state. Existence checks
-- belong to the workflow that creates the reservation.

/-- A release marker records compensation independently of stock changes. -/
def Reservation := entitySchema "example/reservation" 4 {
  id : text, partition : text, orderId : text, sku : text, quantity : integer, released : flag
} identifiedBy id partitionedBy partition

def reservationOrder := Reservation.references (fun r => r.orderId) Order
def reservationItem := Reservation.references (fun r => r.sku) InventoryItem

def sample (partition : String) : Record Reservation.schema.shape :=
  row{ id := "r1", partition := partition, orderId := "o1", sku := "sku1", quantity := 2, released := false }

example : (reservationOrder.key (sample "west") : EntityKey Order) = ⟨"west", "o1"⟩ := rfl
example : (reservationItem.key (sample "east") : EntityKey InventoryItem) = ⟨"east", "sku1"⟩ := rfl
