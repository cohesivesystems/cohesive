import Examples.History

/-! Keep the original ordered view and change its deployment. The named resource
is supplied at startup. Assignment locations enumerate the complete input domain. -/
namespace Picking
open Cohesive Cohesive.Infra
open scoped Cohesive.Entity Cohesive.ExpressionSyntax Cohesive.RelationSyntax

def cutover (history : Deployment) : Deployment :=
  { history with infrastructure := { history.infrastructure with
      pagePublication? := some (publishPages "picks" Assignment (path% location)
        "search" "warehouse-pick-pages" "/warehouse-publications") } }

end Picking
