import Examples.Shared.LocalInfra

/-! Apply a delivery to the already installed fulfillment store. The order
can predate the document. A conflicting reservation cancels the stock update. -/
namespace Benchmark
open Cohesive Cohesive.Storage Cohesive.Infra
open scoped Cohesive.RelationSyntax

/-- Stock counts are absolute, never deltas to be applied twice. -/
def delivery := dataImport {
  sources {
    stock : collection (importShape InventoryItem)
    lines : collection ReservationInput
  }

  upsert InventoryItem from stock
  insert Reservation from lines as line {
    id := line.id
    orderId := line.orderId
    sku := line.sku
    quantity := line.quantity
    released := false
  }
}

/-- Same application, authorities and storage pin as BenchmarkDeployment. -/
def deliveryDeployment := realize service { localInfra with
  id := "fulfillment/delivery"
  imports := delivery }

end Benchmark

def main : IO Unit := Benchmark.deliveryDeployment.exportVerified
