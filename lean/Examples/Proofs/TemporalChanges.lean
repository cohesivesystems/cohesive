import Examples.Reassignment

/-! A workflow subscribes to changes without requiring a review HTTP view. -/
namespace ChangeFlowChecks
open Cohesive Cohesive.Portable Cohesive.Temporal Cohesive.Storage Picking
open scoped Cohesive.RelationSyntax
private def app := Remainder.service
private def scope : IR.Ref := ⟨app.id, app.revision⟩
private def moved := relation {
  from move in reassignments
  select { orderId := move.orderId }
}
private def checkOrder := flow "warehouse/check-order" 1 from moved to Remainder.lookupBalance
  requires { delivery := .atLeastOnce }

private def observe (order : String) : Except String (Option Occurrence) := do
  let .updates u := reassignments | throw "expected change projection"
  Occurrence.changed scope app.partition "move/1" ⟨10, 11⟩ u
    [("order_id", "old")] [("order_id", order), ("id", "line/1")]

#guard (observe "old").toOption.any (·.isNone)
#guard (observe "new").toOption.join.any fun p =>
  (moved.observe scope app.partition p).toOption.join.any fun row =>
    row.origin.sameReplay p && row.value == ("new", ())

private def route := app.linkReceivers [checkOrder]
#guard route.toOption.any fun linked =>
  (linked.graph.incoming (.changes reassignments.target)).any (·.use == .projects) &&
  linked.routes[0]?.any fun r => (observe "new").toOption.join.any fun p =>
    (r.prepare p).toOption.join.any fun i => i.key.origin == p.identity &&
      i.key.flow == checkOrder.direction.target

-- Sharing a projection with a materialized subscription adds no second
-- change producer. Both consumers see the exact same occurrence type.
private def subscribed : Application := { app with apis := reviewApi :: app.apis }
#guard (subscribed.linkReceivers [checkOrder]).toOption.any fun linked =>
  let stream := InteractionGraph.Node.changes reassignments.target
  (linked.graph.incoming stream).size == 1 && (linked.graph.outgoing stream).size == 2

end ChangeFlowChecks
