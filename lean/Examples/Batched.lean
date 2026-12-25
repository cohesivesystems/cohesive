import Examples.Shared.LocalInfra

/-! Bound each commit to two commands. A restart may resubmit the original
document because the occurrence IDs survive a change in batch boundaries. -/
namespace Benchmark
open Cohesive Cohesive.Storage Cohesive.Infra
open scoped Cohesive.RelationSyntax

/-- Group in source order and use one transaction snapshot per batch. -/
def batchedStock := dataImport {
  atomic .batch 2 isolation .snapshot
  sources { lines : collection ReservationInput }
  invoke takeStock from lines as line on line.sku occurrence line.id {
    quantity := line.quantity
  }
}

end Benchmark

def main : IO Unit :=
  (Cohesive.Infra.realize Benchmark.service { Benchmark.localInfra with
    id := "fulfillment/batched", imports := Benchmark.batchedStock }).exportVerified
