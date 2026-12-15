import Cohesive.Portable
import Examples.Shared.Order

open Cohesive Cohesive.Portable
open scoped Cohesive.ExpressionSyntax Cohesive.TransitionSyntax

/-- Bind the shared summary to one local partition. Neither URL nor body
selects the partition. The Store application binds the same query through
its endpoint catalog. -/
def orderRead : Get Order where
  partition := "local"
  path := "/orders/{id}"
  query := orderSummary

/-- The host supplies the ID at commit time. -/
def draftOrder : IR.Create Order where
  id := "orders/create"
  revision := 1
  initial := ("", orderRead.partition, OrderStatus.member "draft", ())

/-- The standalone service also emits the submitted order key. -/
def OrderSubmitted := shape {
  id : text
}

/-- Direct submit touches only the order. Reserving stock is a separate workflow.
On success the collection returns the same projection as GET. A repeated submit
reports the rejection case without changing the order. -/
def orderService : SingleOperation Order.schema Shape.nil
    (object OrderSubmitted) (enumeration SubmissionResult) where
  entity := .declared Order
  operation := "orders/submit"
  source := location%
  action := transition {
    require entity.status == .draft else .notDraft;
    set status := .submitted;
    emit { id := entity.id };
    return .submitted
  }
  invariant := .lit true
  post := ⟨"/orders/{id}/submit", respond { submitted => 200, notDraft => 409 }⟩
  get := some orderRead
  collection := some { create := draftOrder, path := "/orders" }
  repository := .atomicEntity
  seeds := []

example (id : String) : orderService.safe (Order.identity.write id draftOrder.initial) = true := rfl

/-- The fresh draft can be submitted once. Repeating the command rejects
without requiring any inventory or reservation input. -/
theorem direct_submission (id : String) :
    let draft := Order.identity.write id draftOrder.initial
    let submitted : Record Order.schema.shape := (id, orderRead.partition, OrderStatus.member "submitted", ())
    orderService.action.decide draft () =
      .ok ⟨submitted, [(id, ())], SubmissionResult.member "submitted"⟩ ∧
    orderService.action.decide submitted () = .error (SubmissionResult.member "notDraft") :=
  ⟨rfl, rfl⟩

/-- Produce the same two decisions for any ID supplied by a test adapter. -/
def main (args : List String) : IO Unit := do
  if let "fixtures" :: rest := args then
    let id := rest.headD "1"
    let some row := draftOrder.eval [] id | throw (IO.userError "expected fresh key")
    unless (draftOrder.eval [row] id).isNone do throw (IO.userError "duplicate key")
    IO.println (fixture orderService row ()).compress
    let .ok result := orderService.action.decide row () | throw (IO.userError "expected draft")
    IO.println (fixture orderService result.after ()).compress
  else
    exportVerified orderService
