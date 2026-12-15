import Cohesive.Portable
import Examples.Shared.Reservation

open Cohesive Cohesive.Portable
open scoped Cohesive.Entity Cohesive.ExpressionSyntax Cohesive.TransitionSyntax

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
def markReleased : Transition Reservation MarkReleased ReleaseResult ReservationReleased where
  id := "MarkReleased"
  revision := 1
  source := location%
  action := transition {
    require entity.released == false else .alreadyMarked;
    set released := true;
    emit { partition := entity.partition, reservationId := entity.id,
           orderId := entity.orderId, sku := entity.sku, quantity := entity.quantity,
           reason := cmd.reason };
    return .marked
  }

def reservations : EntityModule where
  schema := Reservation.schema
  root := .declared Reservation [reservationOrder, reservationItem]
  invariant := transitionExpr% 1 <= entity.quantity && entity.quantity <= expr(.lit Int32.maxValue.toInt)
  seeds := [sample "west", sample "east"]
  transitions := [markReleased]

def markReleasedApp : Application where
  id := "examples/fulfillment"
  revision := 1
  partition := "west"
  repository := .atomicEntity
  entities := [reservations]
  endpoints := [
    .decision "markReleased" "/partitions/{partition}/reservations/{id}/mark-released" markReleased
      (respond { marked => 200, alreadyMarked => 409 })]

private def markReleasedModel := reservations.model markReleased markReleasedApp.repository

def main (args : List String) : IO Unit := do
  if args == ["fixtures"] then
    for row in reservations.seeds do
      for i in List.finRange ReleaseReason.cases.length do
        let cmd : Record MarkReleased := (⟨i⟩, ())
        IO.println (markReleasedModel.fixture row cmd).compress
        let .ok result := markReleased.action.decide row cmd | throw (IO.userError "expected release")
        IO.println (markReleasedModel.fixture result.after cmd).compress
  else
    markReleasedApp.exportVerified
