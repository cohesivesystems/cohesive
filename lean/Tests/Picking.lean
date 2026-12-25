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
