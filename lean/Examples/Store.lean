import Cohesive.Portable
import Examples.Shared.Order
import Examples.Shared.InventoryItem

open Cohesive Cohesive.Portable
open scoped Cohesive.ExpressionSyntax Cohesive.TransitionSyntax

def submit : Operation Order where
  id := "orders/submit"
  revision := 1
  source := location%
  command := Shape.nil
  action := transition {
    require entity.status == .draft else "OrderNotDraft";
    set status := .submitted;
    return "Submitted"
  }
  responses := [("OrderNotDraft", 409), ("Submitted", 200)]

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

-- Two distinct commands address the same row. Only the workflow may release.
def reserve : Operation InventoryItem where
  id := "inventory/reserve"
  revision := 1
  source := location%
  command := Adjust
  action := transition {
    require cmd.quantity <= entity.available else "Insufficient";
    set available := entity.available - cmd.quantity;
    return "Reserved"
  }
  responses := [("Reserved", 200), ("Insufficient", 409)]

def release : Operation InventoryItem where
  id := "inventory/release"
  revision := 1
  source := location%
  command := Adjust
  action := transition {
    require entity.available <= expr(.lit maxUnits) - cmd.quantity else "Overflow";
    set available := entity.available + cmd.quantity;
    return "Released"
  }
  responses := [("Released", 200), ("Overflow", 409)]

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

def check : Workflow CheckRequest CheckResult where
  id := "store/check"
  revision := 1
  body := .existsRow stockSummary (path% sku)
    (.done (CheckResult.member "present"))
    (.done (CheckResult.member "unknown"))

def FulfillmentRequest := shape { order : text, sku : text }
def FulfillmentResult := enum "store/fulfillment-result" 1 {
  submitted => "Submitted",
  released => "Released",
  releaseFailed => "ReleaseFailed",
  unavailable => "Unavailable",
  unknownOrder => "UnknownOrder"
}

/-- Independent commits. A failed submit requires an explicit release. -/
def fulfill : Workflow FulfillmentRequest FulfillmentResult where
  id := "store/fulfill"
  revision := 1
  body := .existsRow orderSummary (path% order)
    (.call reserve (path% sku) (2, ())
      (.call submit (path% order) () (.done (FulfillmentResult.member "submitted"))
        (.call release (path% sku) (2, ())
          (.done (FulfillmentResult.member "released"))
          (.done (FulfillmentResult.member "releaseFailed"))))
      (.done (FulfillmentResult.member "unavailable")))
    (.done (FulfillmentResult.member "unknownOrder"))

def store : Application where
  id := "example/store"
  revision := 1
  partition := "local"
  repository := .atomicEntity
  entities := [orders, stock]
  workflows := [check, fulfill]
  endpoints := [
    .post "createOrder" "/orders" draft,
    .get "order" "/orders/{id}" orderSummary,
    .post "submit" "/orders/{id}/submit" submit,
    .get "inventory" "/inventory/{id}" stockSummary,
    .post "reserve" "/inventory/{id}/reserve" reserve,
    .post "check" "/check" check,
    .post "fulfill" "/fulfill" fulfill,
    .jsonLines "create" draft, .jsonLines "order" orderSummary,
    .jsonLines "stock" stockSummary, .jsonLines "fulfill" fulfill ]

-- A finite test adapter with one row per entity. Only storage erases the
-- schema. Both key lookup and the actual decision use the supplied definition.
private abbrev Rows := Std.TreeMap String Lean.Json

private def effect : Workflow.Step → StateT Rows (Except String) Bool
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
    let (result, after) ← IO.ofExcept ((fulfill.run store.partition ("1", "sku1", ()) effect).run rows)
    rows := after
    let current ← IO.ofExcept (decode InventoryItem.schema.shape rows[InventoryItem.id]!)
    let read := stockSummary.eval [current] (InventoryItem.key current)
    IO.println (Lean.Json.mkObj [("outcome", .str result.wire),
      ("inventory", Lean.toJson (read.map (encode stockSummary.result)))]).compress
