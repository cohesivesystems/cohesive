import Cohesive.Portable
import Examples.Shared.Store

open Cohesive Cohesive.Portable
open scoped Cohesive.ExpressionSyntax Cohesive.TransitionSyntax Cohesive.WorkflowSyntax

def CheckRequest := shape { sku : text }
def CheckResult := enum "store/check-result" 1 { present => "Present", unknown => "Unknown" }

def check : Workflow CheckRequest CheckResult :=
  workflow "store/check" 1 fun item => do
    require exists stockSummary(item.sku) else .unknown
    return .present

def StoreKeys := shape { order : text, sku : text }

-- One validated quantity feeds both the reservation and its compensation.
open scoped Cohesive.Schema in
def FulfillmentRequest := schema { order : text, sku : text, quantity : Units }

def FulfillmentResult := enum "store/fulfillment-result" 1 {
  submitted => "Submitted",
  released => "Released",
  releaseFailed => "ReleaseFailed",
  unavailable => "Unavailable",
  unknownOrder => "UnknownOrder"
}

/-- Independent commits. A failed submit requires an explicit release. -/
def fulfill : Workflow FulfillmentRequest FulfillmentResult :=
  workflow "store/fulfill" 2 fun request => do
    require exists orderSummary(request.order) else .unknownOrder
    require call reserve(request.sku) { quantity := request.quantity } else .unavailable
    require call submit(request.order) {} else do
      require call release(request.sku) { quantity := request.quantity } else .releaseFailed
      return .released
    return .submitted

/-- Independent observations. This check neither reserves stock nor provides a
transactional snapshot across roots. The subsequent commands still check guards. -/
def ready : Workflow StoreKeys CheckResult :=
  workflow "store/ready" 1 fun keys => {
    parallel all limit 2 {
      order := { exists orderSummary(keys.order) }
      stock := { exists stockSummary(keys.sku) }
    } else return .unknown
    return .present
  }

def store : Application where
  id := "example/store"
  revision := 2
  partition := "local"
  repository := .atomicEntity
  entities := [orders, stock]
  workflows := [check, fulfill, ready]
  apis := [{ endpoints := [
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
    .post "ready" "/ready" ready, .jsonLines "ready" ready ] }]

-- A finite test adapter with one row per entity. Only storage erases the
-- schema. Both key lookup and the actual decision use the supplied definition.
private abbrev Rows := Std.TreeMap String Lean.Json

private def interpretStep : Workflow.Step → StateT Rows (Except String) Bool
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
  -- Run the same sequence through HTTP, JSON Lines and the generated client.
  for q in [0, maxUnits + 1, maxUnits, 2, 1] do
    let observation ← match (fulfill.run store.partition ("1", "sku1", q, ()) interpretStep).run rows with
      | .error reason => pure ("error", Lean.Json.str reason)
      | .ok (result, after) => do
        rows := after
        pure ("outcome", Lean.Json.str result.outcome.wire)
    let current ← IO.ofExcept (decode InventoryItem.schema.shape rows[InventoryItem.id]!)
    let read := stockSummary.eval [current] (InventoryItem.key current)
    IO.println (Lean.Json.mkObj [("quantity", Lean.toJson q), observation,
      ("inventory", Lean.toJson (read.map (encode stockSummary.result)))]).compress
