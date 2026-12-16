import Examples.Shared.StockEvents

/-! Preview the same reservation transition used by the PostgreSQL workflow. -/
open Cohesive Cohesive.Portable Benchmark
open scoped Cohesive.TransitionSyntax Cohesive.Entity

private def items := entityModule InventoryItem {
  invariant := stock.invariant
  seeds := [row{ sku := "sku1", partition := "local", available := 5 }]
  transitions := [takeStock]
}

private def previewApp : Application where
  id := "examples/events"
  revision := 1
  partition := "local"
  repository := .atomicEntity
  entities := [items]
  apis := [{ endpoints := [.decision "reserve" "/partitions/{partition}/stock/{id}/reserve" takeStock
    (respond { reserved => 200, insufficient => 409 })] }]

/-- Exercise one, zero and two emissions with the same stateful command trace. -/
def main (args : List String) : IO Unit := do
  if args == ["fixtures"] then
    let model := items.model takeStock previewApp.repository
    for seed in items.seeds do
      let mut before := seed
      for n in [2, 4, 3] do
        let cmd : Record Adjustment.shape := (n, ())
        IO.println (model.fixture before cmd).compress
        if let .ok result := takeStock.action.decide before cmd then before := result.after
  else
    previewApp.exportVerified
