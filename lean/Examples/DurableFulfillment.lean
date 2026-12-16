import Examples.Shared.LocalInfra

/-! Retain the same G0 process and HTTP contract. PostgreSQL owns the
admission key, serial execution history, effects and final polling result. -/
open Cohesive.Infra Benchmark

def durableFulfillment := realize service { localInfra with
  id := "fulfillment/durable"
  processes := .automaticRecovery
  admission := { capacity := 1000 } }

#guard durableFulfillment.diagnostics.isEmpty
#guard (realize service { localInfra with processes := .automaticRecovery }).diagnostics ==
  [.schedulerUnavailable]
#guard (realize service { localInfra with admission := { capacity := 1000 } }).diagnostics ==
  [.admissionLossUnaccepted]

def main : IO Unit := durableFulfillment.exportVerified
