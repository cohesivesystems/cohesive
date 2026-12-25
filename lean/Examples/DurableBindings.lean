import Examples.Shared.LocalInfra

/-! Forward a recorded quantity across a durable timer. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace BoundStock

def Input := shape { sku : text, dueAt : integer }
def Result := enum "boundStock/result" 1 {
  complete => "Complete", missing => "Missing", declined => "Declined" }

def reserve : Workflow Input Result :=
  workflow "boundStock/reserve" 1 fun item => do
    capture remaining := available from exists stockSummary(item.sku) else .missing
    sleepUntil item.dueAt
    forward takeStock(item.sku) { quantity := remaining } else .declined
    return .complete

def durable := { reserve with durability := .required }
def api : Api where
  name := "boundStock"
  endpoints := [.jsonLines "reserveStock" durable]

def app : Application := { service with
  id := "boundStock/service", revision := 1, workflows := [durable], apis := [api] }

def deployment := realize app { localInfra with
  id := "boundStock/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
end BoundStock

def main : IO Unit := BoundStock.deployment.exportVerified
