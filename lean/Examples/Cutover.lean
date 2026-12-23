import Examples.History

/-! Keep the original ordered view and change its deployment. The named resource
is supplied at startup. Assignment locations enumerate the complete input domain. -/
namespace Picking
open Cohesive Cohesive.Portable Cohesive.Infra
open scoped Cohesive.Entity Cohesive.ExpressionSyntax Cohesive.RelationSyntax

-- Compute and store the entire relation, including an empty replacement.
def eligibleByLocation := CatalogQuery.mk "warehouse/eligible" 1 location% eligible
def allEligible := KeyedMaterialization.rows "warehouse/all-eligible" 1 eligibleByLocation

-- Ordering and the top 50 belong to this computation, independent of serving.
def ranked := KeyedMaterialization.ordered "warehouse/ranked" 1 page

def worker (base : Deployment) : Deployment :=
  realize { base.application with
      queries := eligibleByLocation :: base.application.queries
      apis := [] }
    { base.infrastructure with
      readTables? := some tables
      incrementalPages? := some {}
      pagePublication? := some (publishKeyed allEligible Assignment (path% location)
        "search" "warehouse-eligible") }

def served (history : Deployment) : Deployment :=
  { history with infrastructure := { history.infrastructure with
      pagePublication? := some (publishKeyed ranked Assignment (path% location)
        "search" "warehouse-pick-pages" (serve := some "picks")
        (control := some "/warehouse-publications")) } }

-- Compatibility entry for existing benchmark models with their own query revisions.
def cutover (history : Deployment) : Deployment :=
  { history with infrastructure := { history.infrastructure with
      pagePublication? := some (publishPages "picks" Assignment (path% location)
        "search" "warehouse-pick-pages" "/warehouse-publications") } }

end Picking
