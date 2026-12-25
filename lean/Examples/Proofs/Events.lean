import Examples.Shared.StockEvents

open Cohesive Cohesive.Portable Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.TransitionSyntax

namespace EventTests

private def implicitType : Transition InventoryItem Adjustment ReserveResult StockReserved :=
  transition "tests/implicit" 1 fun item cmd => do
    publish { sku := item.sku, quantity := cmd.quantity }
    return .reserved

private def explicitType : Transition InventoryItem Adjustment ReserveResult StockReserved :=
  transition "tests/explicit" 1 fun item cmd => do
    publish StockReserved { sku := item.sku, quantity := cmd.quantity }
    return .reserved

-- The explicit name is a type check. It adds no executable step.
example : implicitType.action = explicitType.action := rfl

private def Other := event "tests/other" 1 { sku : text, quantity : integer }

private def both : Transition InventoryItem Adjustment ReserveResult [StockReserved, Other] :=
  transition "tests/both" 1 fun item cmd => do
    publish Other { sku := item.sku, quantity := cmd.quantity }
    publish StockReserved { sku := item.sku, quantity := cmd.quantity }
    return .reserved

-- Identical payloads still identify distinct facts in program order.
example : (both.action.decide ("sku", "local", 5, ()) (2, ())).toOption.map
    (fun a => a.emissions.map (fun v => v.contract.id)) =
    some [Other.id, StockReserved.id] := rfl

-- Shape equality does not confer membership or resolve ambiguity.
example : True := by
  fail_if_success
    let _ : Transition InventoryItem Adjustment ReserveResult StockReserved :=
      transition "tests/unknown" 1 fun item cmd => do
        publish Other { sku := item.sku, quantity := cmd.quantity }
        return .reserved
  fail_if_success
    let _ : Transition InventoryItem Adjustment ReserveResult [StockReserved, Other] :=
      transition "tests/ambiguous" 1 fun item cmd => do
        publish { sku := item.sku, quantity := cmd.quantity }
        return .reserved
  fail_if_success
    let _ : Transition InventoryItem Adjustment ReserveResult StockReserved :=
      transition "tests/bad" 1 fun item _ => do
        publish StockReserved { sku := item.sku, quantity := item.sku }
        return .reserved
  fail_if_success
    let _ : Transition InventoryItem Adjustment ReserveResult [StockReserved, StockDepleted] :=
      transition "tests/unambiguous-shape" 1 fun item _ => do
        publish { sku := item.sku }
        return .reserved
  fail_if_success
    let _ : Transition InventoryItem Adjustment ReserveResult :=
      transition "tests/empty" 1 fun item _ => do
        publish { sku := item.sku }
        return .reserved
  trivial

-- Even an unselected contract participates in admission. An application
-- may share an exact declaration, never conflicting definitions of one ID.
private def unused (specs : List EventContract) :
    Transition InventoryItem Adjustment ReserveResult specs :=
  transition "tests/unused" 1 fun _ _ => do
    return .reserved

private def linked (specs : List EventContract) : Except String Unit := do
  let app : Application := {
    id := "tests/events", revision := 1, partition := "local", repository := .atomicEntity
    entities := [{ stock with transitions := [.pack both, .pack (unused specs)] }]
    apis := [{ endpoints := [.jsonLines "both" both] }] }
  let _ ← app.lower

#guard (linked [StockReserved]).isOk
#guard match linked [Other, Other] with
  | .error e => e.contains "duplicate event contract ID"
  | _ => false
#guard match linked [event "tests/other" 2 { sku : text }] with
  | .error e => e.contains "conflicting event contract tests/other"
  | _ => false

end EventTests
