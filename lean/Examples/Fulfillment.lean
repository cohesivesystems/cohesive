import Cohesive.Portable
import Examples.Shared.InventoryItem
import Examples.Shared.Order

open Cohesive Cohesive.Portable
open scoped Cohesive.Entity Cohesive.ExpressionSyntax Cohesive.TransitionSyntax

-- Order and InventoryItem are the same definitions used by the standalone
-- order and stock applications. The reservation stores their local IDs.
-- Resolving a reference below projects a key within this partition.
-- It neither reads those rows nor changes their state. Existence checks
-- belong to the workflow that creates the reservation.

/-- A release marker records compensation independently of stock changes. -/
def Reservation := entitySchema "example/reservation" 4 {
  id : text, partition : text, orderId : text, sku : text, quantity : integer, released : flag
} identifiedBy id partitionedBy partition

def reservationOrder := Reservation.references (path% orderId) Order
def reservationItem := Reservation.references (path% sku) InventoryItem

def sample (partition : String) : Record Reservation.schema.shape :=
  ("r1", partition, "o1", "sku1", 2, false, ())

example : (reservationOrder.key (sample "west") : EntityKey Order) = ⟨"west", "o1"⟩ := rfl
example : (reservationItem.key (sample "east") : EntityKey InventoryItem) = ⟨"east", "sku1"⟩ := rfl

def ReleaseReason := enum "reservation/reason" 1 {
  cancelled => "OrderCancelled", expired => "ReservationExpired"
}

def MarkReleased := shape { reason : enumeration ReleaseReason }
def ReservationReleased := shape {
  partition : text, reservationId : text, orderId : text, sku : text,
  quantity : integer, reason : enumeration ReleaseReason
}
def ReleaseResult := enum "reservation/result" 1 {
  marked => "Marked", alreadyMarked => "AlreadyMarked"
}

-- This operation only records the release marker on one reservation.
def markReleased : SingleOperation Reservation.schema MarkReleased
    (object ReservationReleased) (enumeration ReleaseResult) where
  entity := .declared Reservation [reservationOrder, reservationItem]
  operation := "MarkReleased"
  source := location%
  action := transition {
    require entity.released == false else .alreadyMarked;
    set released := true;
    emit { partition := entity.partition, reservationId := entity.id,
           orderId := entity.orderId, sku := entity.sku, quantity := entity.quantity,
           reason := cmd.reason };
    return .marked
  }
  invariant := transitionExpr% 1 <= entity.quantity && entity.quantity <= expr(.lit Int32.maxValue.toInt)
  post := ⟨"/partitions/{partition}/reservations/{id}/mark-released",
    respond { marked => 200, alreadyMarked => 409 }⟩
  repository := .atomicEntity
  seeds := [sample "west", sample "east"]

def main (args : List String) : IO Unit := do
  if args == ["fixtures"] then
    for row in markReleased.seeds do
      for i in List.finRange ReleaseReason.cases.length do
        let cmd : Record MarkReleased := (⟨i⟩, ())
        IO.println (fixture markReleased row cmd).compress
        let .ok result := markReleased.action.decide row cmd | throw (IO.userError "expected release")
        IO.println (fixture markReleased result.after cmd).compress
  else
    exportVerified markReleased
