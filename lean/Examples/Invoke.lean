import Examples.Shared.LocalInfra

/-! Apply stock reservations using the same command as order fulfillment. -/
namespace Benchmark
open Cohesive Cohesive.Storage Cohesive.Infra
open scoped Cohesive.RelationSyntax

/-- The source owns stable occurrence IDs. Many rows can address one SKU. -/
def stockRequests := dataImport {
  sources { lines : collection ReservationInput }
  invoke takeStock from lines as line on line.sku occurrence line.id {
    quantity := line.quantity
  }
}

/-- Reuse the installed application and its trusted partition. -/
def stockRequestDeployment := realize service { localInfra with
  id := "fulfillment/stock-requests"
  imports := stockRequests }

end Benchmark

def main : IO Unit := Benchmark.stockRequestDeployment.exportVerified
