import Examples.Inventory
import Examples.Shared.Reservation

/-!
# Authoring projections preserve typed terms

These equalities reduce in the kernel, before JSON encoding or interpretation.
-/
open Cohesive Cohesive.Portable
open scoped Cohesive.Schema Cohesive.TransitionSyntax

namespace Authoring

-- No caller-supplied field order can swap the two strings.
private def west : Record InventoryItem.schema.shape :=
  row{ available := 5, partition := "west", sku := "sku1" }

example : west = ("sku1", "west", 5, ()) := rfl
example : InventoryItem.key west = ⟨"west", "sku1"⟩ := rfl

private def original : EntityModule where
  «schema» := InventoryItem.schema
  root := InventoryItem
  invariant := transitionExpr% 0 <= entity.available && entity.available <= expr(.lit maxStock)
  seeds := [("sku1", "west", 5, ()), ("sku1", "east", maxStock, ())]
  transitions := [inventory]
  queries := [inventoryRead.query]

example : items = original := rfl
example : items.lower "west" = original.lower "west" := rfl

-- A row may contain nested typed records and ordinary Lean values.
private def alias := shape { stock : object InventoryItem.schema.shape, enabled : flag }
example : (row{ enabled := true, stock := row{ partition := "west", available := 5, sku := "sku1" } } :
    Record alias) = (west, true, ()) := rfl

-- External keys remain separate from the typed state.
private abbrev externalRoot : Binding InventoryItem.schema := .external "stock"
private def externalRows := entityModule externalRoot {
  invariant := .lit true
  seeds := [("key", row{ sku := "sku1", available := 5, partition := "west" })]
  transitions := []
}

example : externalRows.seeds = [("key", west)] := rfl

private def linked := entityModule Reservation references [reservationItem, reservationOrder] {
  invariant := .lit true
  transitions := []
}
example : linked.root = .declared Reservation [reservationItem, reservationOrder] := rfl

private def inlineLinks := entityModule Reservation {
  references {
    sku → InventoryItem
    orderId → Order
  }
  invariant := true
  transitions := []
}
example : inlineLinks = linked := rfl

example : True := by
  fail_if_success
    let _ := entityModule Reservation {
      references { quantity → InventoryItem }
      invariant := true
      transitions := [] }
  fail_if_success
    let _ := entityModule Reservation {
      references { partition → Order }
      invariant := true
      transitions := [] }
  fail_if_success
    let _ := entityModule Reservation {
      references { sku → Order, sku → InventoryItem }
      invariant := true
      transitions := [] }
  trivial

-- Bare names retain scope. Infer the scalar even when neither operand of
-- equality is a field. Dotted identifiers still select a DSL binding.
example (limit : Int) : (transitionExpr% limit == maxStock : Expr .nil .nil flag) =
    .eq (k := .integer) (.lit limit) (.lit maxStock) := rfl
example : (transitionExpr% lit(Int32.maxValue.toInt) : Expr .nil .nil integer) = .lit maxStock := rfl
example (n : Nat) : (transitionExpr% n : Expr .nil .nil integer) = .lit (Int.ofNat n) := rfl
example (s : String) : (transitionExpr% s : Expr .nil .nil text) = .lit s := rfl
example (ok : Bool) : (transitionExpr% ok : Expr .nil .nil flag) = .lit ok := rfl
example (c : Case StockChange) :
    (transitionExpr% c : Expr .nil .nil (enumeration StockChange)) = .lit c := rfl

/-- error: duplicate row field 'sku' -/
#guard_msgs in
example : Record InventoryItem.schema.shape :=
  row{ sku := "one", partition := "west", sku := "two", available := 5 }

/-- error: missing row field 'partition' -/
#guard_msgs in
example : Record InventoryItem.schema.shape := row{ sku := "one", available := 5 }

/-- error: unexpected row field 'extra' -/
#guard_msgs in
example : Record InventoryItem.schema.shape :=
  row{ sku := "one", partition := "west", available := 5, extra := true }

example : True := by
  fail_if_success
    let _ : Record InventoryItem.schema.shape :=
      row{ sku := "one", partition := "west", available := false }
  fail_if_success
    let _ : Expr .nil .nil text := transitionExpr% maxStock
  fail_if_success
    let _ : Expr .nil .nil integer := transitionExpr% lit([1, 2])
  fail_if_success
    let _ := entityModule Reservation { invariant := .lit true, transitions := [inventory] }
  fail_if_success
    let _ := entityModule InventoryItem references [reservationItem] {
      invariant := .lit true, transitions := [] }
  trivial

end Authoring
