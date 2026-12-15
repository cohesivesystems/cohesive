import Cohesive.Portable
import Examples.Shared.OrderStatus

open Cohesive Cohesive.Portable
open scoped Cohesive.TransitionSyntax

-- A minimal unpartitioned state for the original v2 enum example.
-- Fulfillment.lean uses the same wire tokens on an explicit entity.
-- The command carries the expected value so a stale caller can
-- distinguish a concurrent update from a rejected transition.
-- The partitioned model derives the key from its own state.

def Order := shape { status : enumeration OrderStatus }
def Submit := shape { expected : enumeration OrderStatus }

abbrev orderRoot : Binding Order := .external "Order"

def submitOrder : Command orderRoot Submit where
  id := "Submit"
  revision := 1
  source := location%
  action := transition {
    require entity.status == cmd.expected else "stale";
    require entity.status == .draft else "not-draft";
    set status := .submitted;
    return "submitted"
  }

def orders : EntityModule where
  schema := Order
  root := orderRoot
  invariant := .lit true
  seeds := [("example", (OrderStatus.member "draft", ()))]
  transitions := [submitOrder]

def submitOrderApp : Application where
  id := "examples/orders"
  revision := 1
  partition := "local"
  repository := .atomicEntity
  entities := [orders]
  endpoints := [
    .decision "submitOrder" "/orders/{id}/submit" submitOrder
      [("stale", 409), ("not-draft", 409), ("submitted", 200)]]

private def submitOrderModel := orders.model submitOrder submitOrderApp.repository

/-- The guard order is observable. Only a matching draft may become submitted. -/
theorem submit_contract (current expected : Case OrderStatus) :
    submitOrder.action.decide (current, ()) (expected, ()) =
      if current != expected then .error "stale"
      else if current != OrderStatus.member "draft" then .error "not-draft"
      else .ok ⟨(OrderStatus.member "submitted", ()), [], "submitted"⟩ := by
  cases h : current == expected <;> cases d : current == OrderStatus.member "draft" <;>
    simp [submitOrder, Transition.decide, Expr.eval, Scalar.equal, Path.read,
      Body.run, Path.write, bne, List.find?, h, d]

def main (args : List String) : IO Unit := do
  if args == ["fixtures"] then
    for status in List.finRange OrderStatus.cases.length do
      for expected in List.finRange OrderStatus.cases.length do
        IO.println (submitOrderModel.fixture (⟨status⟩, ()) (⟨expected⟩, ())).compress
  else
    submitOrderApp.exportVerified
