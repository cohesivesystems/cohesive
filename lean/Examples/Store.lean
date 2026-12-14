import Cohesive.Portable
import Examples.Shared.Order
import Examples.Shared.InventoryItem

open Cohesive Cohesive.Portable
open scoped Cohesive.ExpressionSyntax Cohesive.TransitionSyntax Cohesive.WorkflowSyntax

/-- Submit a draft order. The entity key is sufficient to address the order. -/
def submit : Transition Order Shape.nil SubmissionResult :=
  transition "orders/submit" 1 fun order _ => do
    require order.status == .draft else .notDraft
    set status := .submitted
    return .submitted

/-- The create operation supplies the initial status. The repository replaces
the empty ID when it commits a new order in the local partition. -/
def draft : IR.Create Order where
  id := "orders/create"
  revision := 1
  initial := ("", "local", OrderStatus.member "draft", ())

/-- Register the shared order summary once. The fulfillment workflow can
check for an order through the same query served by both public adapters. -/
def orders : EntityModule where
  schema := Order.schema
  root := Order
  invariant := .lit true
  transitions := [submit]
  queries := [orderSummary]
  creates := [draft]

abbrev maxUnits := Int32.maxValue.toInt

abbrev Units : Refinement where
  id := "store/units"
  revision := 1
  code := "quantity.positive"
  message := "Supply a positive stock quantity."
  bounds := .range 1 maxUnits

open scoped Cohesive.Schema in
def Adjust := schema {
  quantity : Units
}

def ReserveResult := enum "inventory/reservation" 1 {
  reserved => "Reserved", insufficient => "Insufficient"
}

def ReleaseResult := enum "inventory/release-result" 1 {
  released => "Released", overflow => "Overflow"
}

/-- Reserve validated units from the original inventory snapshot. -/
def reserve : Transition InventoryItem Adjust ReserveResult :=
  transition "inventory/reserve" 1 fun entity cmd => do
    require cmd.quantity <= entity.available else .insufficient
    set available := entity.available - cmd.quantity
    return .reserved

/-- Compensate a reservation within capacity. Only the workflow exposes this action. -/
def release : Transition InventoryItem Adjust ReleaseResult :=
  transition "inventory/release" 1 fun item adjustment => do
    require item.available <= expr(.lit maxUnits) - adjustment.quantity else .overflow
    set available := item.available + adjustment.quantity
    return .released

def stockSummary := query InventoryItem "inventory/summary" 1 {
  select {
    sku := entity.sku
    available := entity.available
  }
}

def stock : EntityModule where
  schema := InventoryItem.schema
  root := InventoryItem
  invariant := transitionExpr% 0 <= entity.available && entity.available <= expr(.lit maxUnits)
  seeds := [("sku1", "local", 5, ())]
  transitions := [reserve, release]
  queries := [stockSummary]

def CheckRequest := shape { sku : text }
def CheckResult := enum "store/check-result" 1 { present => "Present", unknown => "Unknown" }

def check : Workflow CheckRequest CheckResult :=
  workflow "store/check" 1 fun item => do
    require exists stockSummary(item.sku) else .unknown
    return .present

def FulfillmentRequest := shape { order : text, sku : text }
def FulfillmentResult := enum "store/fulfillment-result" 1 {
  submitted => "Submitted",
  released => "Released",
  releaseFailed => "ReleaseFailed",
  unavailable => "Unavailable",
  unknownOrder => "UnknownOrder"
}

/-- Independent commits. A failed submit requires an explicit release. -/
def fulfill : Workflow FulfillmentRequest FulfillmentResult :=
  workflow "store/fulfill" 1 fun request => do
    require exists orderSummary(request.order) else .unknownOrder
    require call reserve(request.sku) { quantity := 2 } else .unavailable
    require call submit(request.order) {} else do
      require call release(request.sku) { quantity := 2 } else .releaseFailed
      return .released
    return .submitted

/-- Independent observations. This check neither reserves stock nor provides a
transactional snapshot across roots. The subsequent commands still check guards. -/
def ready : Workflow FulfillmentRequest CheckResult :=
  workflow "store/ready" 1 fun keys => {
    parallel all limit 2 {
      order := { exists orderSummary(keys.order) }
      stock := { exists stockSummary(keys.sku) }
    } else return .unknown
    return .present
  }

def store : Application where
  id := "example/store"
  revision := 1
  partition := "local"
  repository := .atomicEntity
  entities := [orders, stock]
  workflows := [check, fulfill, ready]
  endpoints := [
    .post "createOrder" "/orders" draft,
    .get "order" "/orders/{id}" orderSummary,
    .post "submit" "/orders/{id}/submit" submit
      (respond { submitted => 200, notDraft => 409 }),
    .get "inventory" "/inventory/{id}" stockSummary,
    .post "reserve" "/inventory/{id}/reserve" reserve
      (respond { reserved => 200, insufficient => 409 }),
    .post "check" "/check" check,
    .post "fulfill" "/fulfill" fulfill,
    .jsonLines "create" draft, .jsonLines "order" orderSummary,
    .jsonLines "stock" stockSummary, .jsonLines "fulfill" fulfill,
    .post "ready" "/ready" ready, .jsonLines "ready" ready ]

-- A finite test adapter with one row per entity. Only storage erases the
-- schema. Both key lookup and the actual decision use the supplied definition.
private abbrev Rows := Std.TreeMap String Lean.Json

private def interpretStep : Workflow.Step → StateT Rows (Except String) Bool
  | .someRows .. => throw "unexpected catalog read"
  | .existsRow (root := root) q key => do
    let some raw := (← get)[root.id]? | return false
    let row ← ofExcept (decode root.schema.shape raw)
    return (q.eval [row] key).isSome
  | .call (root := root) op key cmd => do
    let some raw := (← get)[root.id]? | return false
    let row ← ofExcept (decode root.schema.shape raw)
    unless root.key row == key do return false
    match op.action.decide row cmd with
    | .error _ => return false
    | .ok result =>
      modify (·.insert root.id (encode root.schema.shape result.after))
      return true

def main (args : List String) : IO Unit := do
  if args != ["fixtures"] then return ← store.exportVerified
  let some order := draft.eval [] "1" | throw (IO.userError "expected order")
  let some item := stock.seeds.head? | throw (IO.userError "expected stock")
  let mut rows : Rows := Std.TreeMap.ofList [
    (Order.id, encode Order.schema.shape order),
    (InventoryItem.id, encode InventoryItem.schema.shape item)]
  for _ in [:2] do
    let (result, after) ← IO.ofExcept ((fulfill.run store.partition ("1", "sku1", ()) interpretStep).run rows)
    rows := after
    let current ← IO.ofExcept (decode InventoryItem.schema.shape rows[InventoryItem.id]!)
    let read := stockSummary.eval [current] (InventoryItem.key current)
    IO.println (Lean.Json.mkObj [("outcome", .str result.outcome.wire),
      ("inventory", Lean.toJson (read.map (encode stockSummary.result)))]).compress
