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
      pagePublication? := some (publishKeyed allEligible Assignment (fun a => a.location)
        "search" "warehouse-eligible") }

def served (history : Deployment) : Deployment :=
  { history with infrastructure := { history.infrastructure with
      pagePublication? := some (publishKeyed ranked Assignment (fun a => a.location)
        "search" "warehouse-pick-pages" (serve := some "picks")
        (control := some "/warehouse-publications")) } }

-- Compatibility entry for existing benchmark models with their own query revisions.
def cutover (history : Deployment) : Deployment :=
  { history with infrastructure := { history.infrastructure with
      pagePublication? := some (publishPages "picks" Assignment (fun a => a.location)
        "search" "warehouse-pick-pages" "/warehouse-publications") } }

-- Both computations share a physical assignment source. Query parameters
-- determine the key types. The projected names can differ from column names.
def byRank := relation db fun p : (shape { site : text, rank : integer }) => {
  from a in Assignment where a.location == p.site && a.priority == p.rank
  select { orderId := a.order_id }
}

def byPriority := relation db fun p : (shape { rank : integer }) => {
  from a in Assignment where a.priority == p.rank
  select { orderId := a.order_id, location := a.location }
}

def atSite := CatalogQuery.mk "warehouse/at-site" 1 location% byRank
def atPriority := CatalogQuery.mk "warehouse/at-priority" 1 location% byPriority
def siteOrders := KeyedMaterialization.rows "warehouse/site-orders" 1 atSite
def priorityOrders := KeyedMaterialization.rows "warehouse/priority-orders" 1 atPriority

def perSite := publishKeyed siteOrders Assignment
  (fun a => { rank := a.priority, site := a.location })
  "search" "warehouse-site-orders"

def perPriority := publishKeyed priorityOrders Assignment
  (fun a => { rank := a.priority })
  "search" "warehouse-priority-orders"

def workers (base : Deployment) : Deployment :=
  realize { base.application with
      queries := atSite :: atPriority :: eligibleByLocation :: base.application.queries
      apis := [] }
    { base.infrastructure with
      readTables? := some tables
      keyedPublications? := some [perSite, perPriority, publishKeyed allEligible Assignment
        (fun a => a.location) "search" "warehouse-eligible"] }

end Picking
