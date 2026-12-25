import Examples.Picking

/-! Publish a staged warehouse ticket to both live relations in a single commit. -/
namespace History
open Cohesive Cohesive.Portable Cohesive.Infra Picking
open scoped Cohesive.Entity Cohesive.ExpressionSyntax

def TicketRow := shape {
  batch_id : text, ordinal : integer, order_id : text, location : text,
  priority : integer, sku : text, quantity : integer
}

def tickets : Backfill where
  id := "warehouse/history"
  revision := 1
  source := location%
  row := TicketRow
  table := "picking_history"
  batch := path% batch_id
  ordinal := path% ordinal
  outputs := [
    appendTo Assignment (projection fun t => {
      order_id := t.order_id location := t.location priority := t.priority }),
    appendTo Line (projection fun t => {
      id := t.order_id order_id := t.order_id sku := t.sku quantity := t.quantity })]
  path := "/picking-imports/{id}"
  maxRate := 128

def extend (ranked : Deployment) : Deployment :=
  { ranked with infrastructure := { ranked.infrastructure with backfill? := some tickets } }

end History
