import Examples.History

/-! Check the actual coordinator contract before exercising forged deployments in Rust. -/
open Cohesive Cohesive.Portable Cohesive.Infra
open scoped Cohesive.WorkflowSyntax

private def warehouse := Picking.extend Remainder.deployment

private def arithmetic : Workflow Remainder.Amount Remainder.Result :=
  workflow "test/check" 1 fun input => do
    require 1 <= input.quantity - 1 else .conflict
    return .applied

private def rejects (d : Deployment) (parts : List String) : Bool :=
  match d.checkLinks with
  | .error message => parts.all (message.contains ·)
  | .ok _ => false

-- Check the same source errors before SMT, packaging or launching PostgreSQL.
#guard warehouse.checkLinks.isOk
#guard Remainder.deployment.checkLinks.isOk

private def withTables (tables : Option (List ReadTable)) : Deployment :=
  { warehouse with infrastructure := { warehouse.infrastructure with readTables? := tables } }

#guard rejects (withTables none)
  [Picking.pickList.source, "warehouse/pick-list@1", "unbound query source 'warehouse/assignment'",
    "revision 1", "readTable", "Application.entities"]
#guard (withTables none).assurance.toOption.isNone
#guard Picking.tables.zipIdx.all fun (table, i) =>
  rejects (withTables (some (Picking.tables.eraseIdx i)))
    ["warehouse/pick-list@1", s!"unbound query source '{table.subject.id}'", "readTables?"]

-- Every registered catalog is prepared, including a query with no public
-- route. A same-named application root at a different revision cannot serve it.
open scoped Cohesive.RelationSyntax
private def previous : Entity Remainder.Purchase.schema :=
  { Remainder.Purchase with revision := 6, valid := by decide }
private def oldCatalog := catalog [previous]
private def oldOrders := relation oldCatalog fun p : Benchmark.Key => {
  from o in previous where o.id == p.orderId
  select { remaining := o.remaining }
}
private def oldQuery := CatalogQuery.mk "orders/previous" 1 location% oldOrders
#guard rejects { Remainder.deployment with application := { Remainder.service with
    queries := Remainder.service.queries ++ [CatalogQuery.Packed.pack oldQuery] } }
  ["orders/previous@1", "unbound query source 'example/order'", "revision 6"]

#guard rejects { Remainder.deployment with application := { Remainder.service with
    workflows := arithmetic :: Remainder.service.workflows } }
  ["Picking.lean", "test/check@1", "overflow evidence", "verified transition"]
#guard rejects { warehouse with infrastructure := { warehouse.infrastructure with
    imports := warehouse.infrastructure.imports.tail } }
  ["example/order", "missing seed", "readTable"]
#guard rejects { warehouse with infrastructure := { warehouse.infrastructure with
    readTables? := some [readTable Remainder.Purchase "orders" []] } }
  ["example/order", "readTable", "Application.entities"]

#eval show IO Unit from do
  let first :: rest := Picking.tables | throw (IO.userError "missing tables")
  for keys in [["key"], ["priority"], ["order_id", "order_id"]] do
    let infra := { warehouse.infrastructure with
      readTables? := some ({ first with keys } :: rest) }
    let bad := { warehouse with infrastructure := infra }
    if let .ok _ := bad.assurance then throw (IO.userError "invalid key admitted")
  warehouse.exportVerified
  (History.extend warehouse).exportVerified
