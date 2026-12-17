import Examples.History

/-! Check the actual coordinator contract before exercising forged deployments in Rust. -/
open Cohesive.Infra

private def warehouse := Picking.extend Remainder.deployment

#eval show IO Unit from do
  let first :: rest := Picking.tables | throw (IO.userError "missing tables")
  for keys in [["key"], ["priority"], ["order_id", "order_id"]] do
    let infra := { warehouse.infrastructure with
      readTables? := some ({ first with keys } :: rest) }
    let bad := { warehouse with infrastructure := infra }
    if let .ok _ := bad.assurance then throw (IO.userError "invalid key admitted")
  warehouse.exportVerified
  (History.extend warehouse).exportVerified
