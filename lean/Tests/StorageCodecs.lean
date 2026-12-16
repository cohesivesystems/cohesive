import Examples.Benchmark

/-! A verified command-only projection of the benchmark for shared storage tests. -/
open Cohesive.Portable

-- Exercise command replay independently from HTTP, workflows and query placement.
private def storage : Application where
  id := "storage/test"
  revision := 1
  partition := Benchmark.service.partition
  repository := .atomicReceipts
  entities := [orders, Benchmark.inventory, Benchmark.reservations]
  apis := [{ endpoints := [.jsonLines "stock" stockSummary, .jsonLines "take" Benchmark.takeStock,
    .jsonLines "release" Benchmark.putBack, .jsonLines "record" Benchmark.recordLine,
    .jsonLines "reservation" Benchmark.byId] }]

#eval do
  IO.println (← storage.verifiedPayload).compress
