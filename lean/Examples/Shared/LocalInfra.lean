import Examples.Benchmark
import Cohesive.Deployment

/-! Operator-owned local environment for the public fulfillment benchmark. -/
namespace Benchmark
open Cohesive.Infra

def database : Postgres where
  connection := "primary"
  version := 17
  durability := .synchronous
  isolation := .readCommitted

def localInfra : Infrastructure where
  id := "fulfillment/local"
  revision := 1
  resources := [.postgres database]
  entities := .optimistic
  processes := .serialReplay
  admission := {
    capacity := 1000
    acceptLoss? := some {
      owner := "fulfillment benchmark"
      reason := "The harness recreates the database and starts a fresh run after a host failure." } }

end Benchmark
