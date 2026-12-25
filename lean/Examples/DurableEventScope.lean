import Examples.Proofs.EventScope

/-! The same authored review used by the Lean replay checks runs on the PostgreSQL journal. -/
open Cohesive Cohesive.Infra Cohesive.Portable Benchmark

namespace ReviewScope

def app : Application := {service with
  id := "review/service", revision := 1, workflows := [durable]
  apis := [{name := "reviews", endpoints := [.jsonLines "review" durable]}]}

def deployment := realize app {localInfra with
  id := "review/deployment", processes := .postgres database, admission := {capacity := 100}}

#guard deployment.diagnostics.isEmpty
end ReviewScope

def main : IO Unit := ReviewScope.deployment.exportVerified
