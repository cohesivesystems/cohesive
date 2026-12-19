import Examples.Cutover

/-! Each line contributes to demand for its order alone. The assignment
selects that order's page, so a move can affect only the two locations. -/
namespace Picking
open Cohesive Cohesive.Infra
open scoped Cohesive.Entity Cohesive.ExpressionSyntax Cohesive.RelationSyntax

def reassignment (published : Deployment) : Deployment :=
  { published with infrastructure := { published.infrastructure with
      reassignment? := some (trackReassignments Line (path% id) (path% order_id)
        Assignment (path% order_id)
        (keyLabel := "lineId") (previousLabel := "previousOrderId") (currentLabel := "orderId")
        (reviews := "/fulfillment-reviews")
        (reviewControl := "/warehouse-consumers/reviews")
        (pageControl := "/warehouse-consumers/search")) } }

end Picking
