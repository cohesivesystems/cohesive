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

def orderSummary : IR.PointRead Order where
  id := "orders/summary"
  revision := 1
  result := shape { id : text, status : enumeration OrderStatus }
  project := .cons (path% id) (.cons (path% status) .nil)

def draft : IR.Create Order where
  id := "orders/create"
  revision := 1
  initial := ("", "local", OrderStatus.member "draft", ())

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
def Adjust := schema { quantity : Units }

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

def stockSummary : IR.PointRead InventoryItem where
  id := "inventory/summary"
  revision := 1
  result := shape { sku : text, available : integer }
  project := .cons (path% sku) (.cons (path% available) .nil)

def stock : EntityModule where
  schema := InventoryItem.schema
  root := InventoryItem
  invariant := transitionExpr% 0 <= entity.available && entity.available <= expr(.lit maxUnits)
  seeds := [("sku1", "local", 5, ())]
  transitions := [reserve, release]
  queries := [stockSummary]

def check : Target := ⟨"store/check", 1⟩
def fulfill : Target := ⟨"store/fulfill", 1⟩

/-- Independent commits. A failed submit requires an explicit release. -/
def fulfillTwo : Workflow :=
  .existsRow orderSummary.target "order"
    (.call reserve "sku" (2, ())
      (.call submit "order" () (.done "Submitted")
        (.call release "sku" (2, ()) (.done "Released") (.done "ReleaseFailed")))
      (.done "Unavailable"))
    (.done "UnknownOrder")

def store : Application where
  id := "example/store"
  revision := 1
  partition := "local"
  repository := .atomicEntity
  entities := [orders, stock]
  workflows := [(check, .existsRow stockSummary.target "sku" (.done "Present") (.done "Unknown")),
                (fulfill, fulfillTwo)]
  endpoints := [
    .http "createOrder" "/orders" draft.target,
    .http "order" "/orders/{id}" orderSummary.target,
    .http "submit" "/orders/{id}/submit" submit.target,
    .http "inventory" "/inventory/{id}" stockSummary.target,
    .http "reserve" "/inventory/{id}/reserve" reserve.target,
    .http "check" "/check" check,
    .http "fulfill" "/fulfill" fulfill,
    .jsonLines "create" draft.target, .jsonLines "order" orderSummary.target,
    .jsonLines "stock" stockSummary.target, .jsonLines "fulfill" fulfill ]

-- A finite test adapter for one order and SKU. Exercise the declared workflow
-- against Lean decisions and compare the resulting views with both Rust adapters.
private abbrev Rows := Record Order.schema.shape × Record InventoryItem.schema.shape

private def effect (target : Target) (_ : String) (input : Option Lean.Json) :
    StateT Rows (Except String) Bool := do
  let (order, item) ← get
  if target == orderSummary.target then return true
  if target == submit.target then
    match submit.action.decide order () with
    | .error _ => return false
    | .ok result => modify (fun _ => (result.after, item)); return true
  unless target == reserve.target || target == release.target do throw "unknown transition"
  let some raw := input | throw "missing command"
  let cmd ← ofExcept (decodeCommand ({} : InputContract Adjust) raw)
  let decision := if target == reserve.target then reserve.action.decide item cmd
    else release.action.decide item cmd
  match decision with
  | .error _ => return false
  | .ok result => modify (fun _ => (order, result.after)); return true

def main (args : List String) : IO Unit := do
  if args != ["fixtures"] then return ← store.exportVerified
  let some order := draft.eval [] "1" | throw (IO.userError "expected order")
  let some item := stock.seeds.head? | throw (IO.userError "expected stock")
  let mut rows : Rows := (order, item)
  for _ in [:2] do
    let (result, after) ← IO.ofExcept ((fulfillTwo.run effect).run rows)
    rows := after
    let read := stockSummary.eval [after.2] (InventoryItem.key after.2)
    IO.println (Lean.Json.mkObj [("outcome", .str result),
      ("inventory", Lean.toJson (read.map (encode stockSummary.result)))]).compress
