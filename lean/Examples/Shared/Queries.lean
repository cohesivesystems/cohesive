import Cohesive.Portable.Query
import Cohesive.Syntax.Workflow
import Examples.Demand

open Cohesive Cohesive.Portable

namespace Fulfillment

/-- Query deployments supply the database. The model fixes the operation identity. -/
def coverage := CatalogQuery.mk "fulfillment/order-coverage" 1 location% orderCoverage

/-- A nonempty bag means at least one SKU reaches the requested threshold. -/
def demand := CatalogQuery.mk "fulfillment/active-demand" 1 location% activeDemand

/-- Individual reservations in result order, including repeated SKUs. -/
def reservations := CatalogQuery.mk "fulfillment/active-lines" 1 location% activeLines

end Fulfillment
