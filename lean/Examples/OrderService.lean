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
def orderService : Transition Order Shape.nil SubmissionResult OrderSubmitted where
  id := "orders/submit"
  revision := 1
  source := location%
  action := transition {
    require entity.status == .draft else .notDraft;
    set status := .submitted;
    emit { id := entity.id };
    return .submitted
  }

def orders : EntityModule where
  schema := Order.schema
  root := Order
  invariant := .lit true
  seeds := []
  transitions := [orderService]
  queries := [orderRead.query]
  creates := [draftOrder]

def orderServiceApp : Application where
  id := "examples/order-service"
  revision := 1
  partition := orderRead.partition
  repository := .atomicEntity
  entities := [orders]
  endpoints := [
    .get "read" orderRead.path orderRead.query,
    .post "create" "/orders" draftOrder,
    .projected "orderService" "/orders/{id}/submit" orderService
      (respond { submitted => 200, notDraft => 409 }) orderRead.query]

private def orderServiceModel := orders.model orderService orderServiceApp.repository

example (id : String) : orderServiceModel.safe (Order.identity.write id draftOrder.initial) = true := rfl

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
    IO.println (orderServiceModel.fixture row ()).compress
    let .ok result := orderService.action.decide row () | throw (IO.userError "expected draft")
    IO.println (orderServiceModel.fixture result.after ()).compress
  else
    orderServiceApp.exportVerified
