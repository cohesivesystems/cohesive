import Examples.Proofs.Cutover
import Cohesive.Relations.PageSource

/-! Independent adapter artifacts and deployments consumed by the Rust conformance test. -/
open Cohesive Cohesive.Portable Cohesive.Infra Picking
open scoped Cohesive.RelationSyntax

private def matching := relation db fun p : (shape { status : enumeration Remainder.Status, held : flag }) => {
  from o in Remainder.Purchase where o.status == p.status && o.held == p.held
  select { orderId := o.id }
}

private def statuses := CatalogQuery.mk "warehouse/statuses" 1 location% matching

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
