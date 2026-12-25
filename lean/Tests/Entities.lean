import Examples.Fulfillment

open Cohesive
open scoped Cohesive.Entity Cohesive.ExpressionSyntax

example : True := by
  fail_if_success
    let _ := Reservation.references (path% absent) Order
  fail_if_success
    let _ := Reservation.references (path% quantity) InventoryItem
  fail_if_success
    let _ := Reservation.references (path% partition) Order
  fail_if_success
    let _ : EntityKey InventoryItem := reservationOrder.key (sample "west")
  fail_if_success
    let _ := entitySchema "bad" 1 { n : integer, region : text }
      identifiedBy n partitionedBy region
  fail_if_success
    let _ := entitySchema "bad" 1 { id : text } identifiedBy id partitionedBy id
  trivial

example : Reservation.key (sample "west") ≠ Reservation.key (sample "east") := by decide

open Cohesive.Portable
open scoped Cohesive.TransitionSyntax

-- The reason is the exact command member, including when another enum has the same case ID.
example (reason : Case ReleaseReason) :
    markReleased.action.decide (sample "west") (reason, ()) =
      .ok ⟨("r1", "west", "o1", "sku1", 2, true, ()),
        [("west", "r1", "o1", "sku1", 2, reason, ())], ReleaseResult.member "marked"⟩ := rfl

example : True := by
  fail_if_success
    let _ : Record MarkReleased := (OrderStatus.member "cancelled", ())
  fail_if_success
    let _ : Expr Reservation.schema.shape MarkReleased (enumeration ReleaseResult) :=
      transitionExpr% .expired
  fail_if_success
    let _ : Expr Reservation.schema.shape MarkReleased (object ReservationReleased) :=
      transitionExpr% { partition := entity.partition, reservationId := entity.id,
                        orderId := entity.orderId, sku := entity.sku, quantity := entity.quantity,
                        reason := "OrderCancelled" }
  fail_if_success
    let _ : Expr Reservation.schema.shape MarkReleased (object ReservationReleased) :=
      transitionExpr% { partition := entity.partition, reservationId := entity.id }
  fail_if_success
    let _ : ClosedResponses ReleaseResult := respond { marked => 200 }
  fail_if_success
    let _ : ClosedResponses ReleaseResult := respond { marked => 200, marked => 409 }
  fail_if_success
    let _ : ClosedResponses ReleaseResult := respond { marked => 200, expired => 409 }
  trivial
