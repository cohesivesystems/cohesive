import Examples.Availability

open Cohesive
open scoped Cohesive.RelationSyntax

namespace Fulfillment

/-- Lifting a point read preserves the original projection and all key behavior
for every snapshot, including absent keys. The order collection is slot three. -/
theorem order_read_eq (rs : List (Record Reservation.schema.shape))
    (items : List (Record InventoryItem.schema.shape)) (orders : List (Record Order.schema.shape))
    (key : EntityKey Order) :
    sources.read orderSummary ⟨(rs, items, orders, ())⟩ key = orderSummary.eval orders key := rfl

private def reservations : List (Record Reservation.schema.shape) := [
  ("r1", "west", "A", "X", 2, false, ()),
  ("r2", "west", "B", "X", 4, false, ()),
  ("r1", "east", "A", "X", 9, false, ()),
  ("r3", "west", "A", "X", 3, false, ()),
  ("r4", "west", "A", "X", 7, true, ())]

private def rows : sources.Snapshot :=
  ⟨(reservations, [("X", "east", 11, ()), ("X", "west", 0, ())], [], ())⟩

-- No join to Order is implied by the parameter. Every historical reservation
-- survives, in source order, including the release and the repeated SKU.
example : availability.eval rows ⟨"west", "A"⟩ = [
    (("r1", "X", 2, false, ()), some (0, ())),
    (("r3", "X", 3, false, ()), some (0, ())),
    (("r4", "X", 7, true, ()), some (0, ()))] := rfl

example : availability.eval rows ⟨"east", "A"⟩ =
    [(("r1", "X", 9, false, ()), some (11, ()))] := rfl

example : availability.eval rows ⟨"west", "C"⟩ = [] := rfl

-- A match in the wrong partition leaves the required projection intact.
example : availability.eval ⟨(reservations, [("X", "east", 11, ())], [], ())⟩ ⟨"west", "B"⟩ =
    [(("r2", "X", 4, false, ()), none)] := rfl

-- Deliberately use a bag with repeated keys, outside the point-read contract.
-- Keep both matching occurrences and expose both lexical rows in the expression.
private def remaining := relation sources {
  from request in Reservation whereKey reservationOrder
  leftJoin stock via reservationItem
  select { id := request.id }
  optional { difference := stock.available - request.quantity }
}

example : remaining.eval ⟨(reservations, [("X", "west", 7, ()), ("X", "west", 5, ())], [], ())⟩
    ⟨"west", "B"⟩ = [(("r2", ()), some (3, ())), (("r2", ()), some (1, ()))] := rfl

private def oldStock : Entity InventoryItem.schema := {
  id := InventoryItem.id, revision := 3
  identity := InventoryItem.identity, partition := InventoryItem.partition }
private def stale := catalog [Reservation, oldStock, Order]

/-- error: row 'i' is not in scope -/
#guard_msgs in
example := relation sources {
  from r in Reservation whereKey reservationOrder leftJoin i via reservationItem
  select { sku := i.sku } optional { n := i.available }
}

example : True := by
  fail_if_success
    let _ : stale.Snapshot := rows
  fail_if_success
    let _ := catalog [InventoryItem, oldStock]
  fail_if_success
    let _ := availability.eval rows (⟨"west", "A"⟩ : EntityKey InventoryItem)
  fail_if_success
    let _ := sources.read orderSummary rows (⟨"west", "A"⟩ : EntityKey Reservation)
  fail_if_success
    let _ := (catalog [InventoryItem]).read orderSummary
      ⟨([], ())⟩ (⟨"west", "A"⟩ : EntityKey Order)
  fail_if_success
    let _ := relation stale {
      from r in Reservation whereKey reservationOrder leftJoin i via reservationItem
      select { id := r.id } optional { n := i.available } }
  fail_if_success
    let _ := relation sources {
      from r in Reservation whereKey reservationOrder leftJoin r via reservationItem
      select { id := r.id } optional { n := r.available } }
  fail_if_success
    let _ := relation sources {
      from r in Reservation whereKey reservationOrder leftJoin i via reservationItem
      select { id := r.id } optional { n := other.available } }
  fail_if_success
    let _ := relation sources {
      from r in Reservation whereKey reservationOrder leftJoin i via reservationItem
      select { id := r.id } optional { n := i.missing } }
  fail_if_success
    let _ := relation sources {
      from r in Reservation whereKey reservationOrder leftJoin i via reservationItem
      select { id := r.id, id := r.sku } optional { n := i.available } }
  trivial

end Fulfillment
