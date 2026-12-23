import Examples.Proofs.Cutover
import Cohesive.Relations.PageSource

/-! Independent adapter artifacts and deployments consumed by the Rust conformance test. -/
open Cohesive Cohesive.Portable Cohesive.Infra Picking
open scoped Cohesive.RelationSyntax Cohesive.Entity Cohesive.ExpressionSyntax

private def matching := relation db fun p : (shape { status : enumeration Remainder.Status, held : flag }) => {
  from o in Remainder.Purchase where o.status == p.status && o.held == p.held
  select { orderId := o.id }
}

private def statuses := CatalogQuery.mk "warehouse/statuses" 1 location% matching

private def correct (base : Deployment) (endpoints : List Endpoint) : Deployment :=
  { base with application := { base.application with
      apis := { name := "scanner", endpoints } :: base.application.apis } }

private def stockEndpoint : Endpoint :=
  .correction "stockUnits" "/stock" Stock [fun s => s.location, fun s => s.sku]
    (fun s => s.units) "milli" 0 2147483647000

private def editable : Deployment :=
  let base := extend Remainder.deployment
  let tables := [
    readTable Assignment "picking_assignment" [fun a => a.order_id],
    readTable Line "picking_line" [fun l => l.id],
    readScaled Stock "picking_stock" [fun s => s.location, fun s => s.sku]
      (fun s => s.units) "units_milli" 1000 (writable? := some (fun s => s.units))]
  { base with infrastructure := { base.infrastructure with readTables? := some tables } }

-- The list hides zero stock and takes one group. Neither decision may
-- change the preceding sum, nor the result of reading a group directly.
private def inventory := relation db fun p : Site => {
  from s in Stock where s.location == p.location
  select { location := s.location, sku := s.sku, units := s.units, visible := 1 <= s.units }
}
private def balances := windowSum inventory fun s => {
  prior := s.units partitionBy [s.location] orderBy s.units desc s.sku asc
}
private def report := windowSum balances fun s => {
  total := s.units partitionBy [s.location]
}
private def stockQuery := CatalogQuery.mk "stock/report" 1 location% report
private def groups : GroupedView stockQuery := {
  key := fun s => s.sku
  descending := fun s => s.units
  visible := fun s => s.visible
  header := projection fun s => { sku := s.sku total := s.total }
  collection := "items"
  orderBy := fun s => s.location
  columns := projection fun s => { prior := s.prior units := s.units }
  take := 1
}
private def reportEndpoint : Endpoint :=
  .grouped "stockReport" "/report/{id}" groups {maxRows := 4, maxBytes := 4096}

-- Without the SKU tie-breaker two rows at the same level invalidate the
-- entire read, including a detail lookup for an unrelated row.
private def byLevel := windowSum inventory fun s => {
  prior := s.units partitionBy [s.location] orderBy s.units desc
}
private def levels := windowSum byLevel fun s => {
  total := s.units partitionBy [s.location]
}
private def levelQuery := CatalogQuery.mk "stock/levels" 1 location% levels
private def levelGroups : GroupedView levelQuery := { groups with }
private def levelEndpoint : Endpoint :=
  .grouped "levels" "/levels/{id}" levelGroups {maxRows := 4, maxBytes := 4096}

#guard ((correct editable [stockEndpoint, .grouped "bad" "/stock/{id}" groups
  {maxRows := 4, maxBytes := 4096}]).assurance).isOk == false
#guard ((correct (extend Remainder.deployment) [stockEndpoint]).assurance).isOk == false
#guard ((correct editable [stockEndpoint, stockEndpoint]).assurance).isOk == false
#guard ((correct editable [.correction "stockUnits" "/stock" Stock [fun s => s.sku, fun s => s.location]
  (fun s => s.units) "milli" 0 1]).assurance).isOk == false

private def limits := shape { sku : text, ceiling : integer }

private def supplement (name := "stock") (label := "maxPerOrder") (lo : Int := 1) : PointLookup :=
  .integerField name stockSummary "order_limits" limits
    (fun l => l.sku) (fun l => l.ceiling) label lo 2147483647

private def withLimits (bindings : List PointLookup) : Deployment :=
  { correct editable [stockEndpoint, reportEndpoint, levelEndpoint] with lookups := bindings }

#guard (withLimits [supplement "order"]).assurance.isOk == false
#guard (withLimits [supplement "stock" "available"]).assurance.isOk == false
#guard (withLimits [supplement (lo := 2147483648)]).assurance.isOk == false
#guard (withLimits [supplement "stock", supplement "stock"]).assurance.isOk == false

#eval show IO Unit from do
  exportKeyed allEligible
  exportKeyed ranked
  (worker Remainder.deployment).exportVerified
  (served (extend Remainder.deployment)).exportVerified
  exportPage (extend Remainder.deployment).application "picks"
  (cutover (extend Remainder.deployment)).exportVerified
  exportKeyed siteOrders
  exportKeyed priorityOrders
  (workers Remainder.deployment).exportVerified
  exportKeyed (.rows "warehouse/by-status" 1 statuses)
  (withLimits [supplement "stock"]).exportVerified
