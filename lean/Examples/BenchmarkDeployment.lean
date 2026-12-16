import Examples.Benchmark
import Cohesive.Deployment

/-! Operator-owned local environment for the public fulfillment benchmark. -/
namespace Benchmark
open Cohesive.Infra

def database : Postgres where
  version := 17
  durability := .synchronous
  isolation := .readCommitted

def localInfra : Infrastructure where
  id := "fulfillment/local"
  revision := 1
  storage := database
  entities := .optimistic
  processes := .serialReplay
  admission := {
    capacity := 1000
    acceptLoss? := some {
      owner := "fulfillment benchmark"
      reason := "The harness recreates the database and starts a fresh run after a host failure." } }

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
