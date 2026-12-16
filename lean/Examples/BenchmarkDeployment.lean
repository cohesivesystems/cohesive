import Examples.Shared.LocalInfra

namespace Benchmark
open Cohesive.Infra

def deployment := realize service localInfra

#guard deployment.diagnostics.isEmpty
#guard (realize service { localInfra with
  storage := { database with durability := .asynchronous }
  entities := .exclusiveTurns
  processes := .automaticRecovery
  admission := { capacity := 0 } }).diagnostics ==
  [.durabilityConflict, .exclusiveTurnsUnavailable, .schedulerUnavailable,
   .invalidCapacity, .admissionLossUnaccepted]

end Benchmark

def main : IO Unit := Benchmark.deployment.exportVerified
