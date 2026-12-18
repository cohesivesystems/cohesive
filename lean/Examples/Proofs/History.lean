import Examples.History

/-! Recheck all bindings against the same linked service before publication. -/
namespace History
open Cohesive Cohesive.Infra Cohesive.Portable
open scoped Cohesive.Entity Cohesive.ExpressionSyntax

private def admitted (b : Backfill) : Bool :=
  let ranked := Picking.extend Remainder.deployment
  let d := { ranked with infrastructure := { ranked.infrastructure with backfill? := some b } }
  d.assurance.toOption.isSome

#guard admitted tickets
#guard !admitted { tickets with maxRate := 0 }
#guard !admitted { tickets with path := "/locations/{id}/pick-list" }
#guard !admitted { tickets with table := "picking_line" }
#guard !admitted { tickets with outputs := [] }
#guard !admitted { tickets with outputs := tickets.outputs ++ tickets.outputs }
#guard !admitted { tickets with outputs := [
  appendTo Picking.Assignment (projection fun t => {
    order_id := t.order_id location := t.location priority := t.sku })] }

end History
