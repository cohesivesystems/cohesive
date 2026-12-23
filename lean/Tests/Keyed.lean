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

#guard ((correct (extend Remainder.deployment) [stockEndpoint]).assurance).isOk == false
#guard ((correct editable [stockEndpoint, stockEndpoint]).assurance).isOk == false
#guard ((correct editable [.correction "stockUnits" "/stock" Stock [fun s => s.sku, fun s => s.location]
  (fun s => s.units) "milli" 0 1]).assurance).isOk == false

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
  (correct editable [stockEndpoint]).exportVerified
