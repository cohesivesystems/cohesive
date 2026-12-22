import Examples.Shared.LocalInfra

open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace PartitionedStock

def Input := shape { sku : text }
def OrderLine := shape { sku : text, units : integer }
def Line := shape { id : text, warehouse : text, line : object OrderLine }
def Reply := shape { lines : collection Line }
def ChildResult := enum "partitions/child" 1 { reserved => "Reserved", unavailable => "Unavailable" }
def reserveLine : Workflow OrderLine ChildResult :=
  workflow "partitions/line" 1 fun item => do
    require call takeStock(item.sku) { quantity := item.units } else abort .unavailable
    return .reserved

def Result := enum "partitions/result" 1 {
  complete => "Complete", declined => "Declined", refused => "Refused" }

def inspect : Workflow.Request where
  contract := ⟨"partitions/inspect", 1⟩
  receipt := ⟨"partitions/ticket", 1⟩
  scope := "quote"
  accepted := "accepted"
  refused := "refused"

def reserve (name : String) (failure : IR.Process.PartitionFailure) : Workflow Input Result :=
  Workflow.Script.workflowOf name 1 location% do
    let response ← requestRecord inspect Reply else fail .refused
    Workflow.Script.forEachPartition (collection% response.lines) (path% id) reserveLine
      (.field (path% line)) (ChildResult.member "reserved") (ChildResult.member "unavailable")
      { maximumItems := 8, maximumStartsPerActivation := 2, maximumParallelism := 2,
        capacityDomains := [("east", 1), ("west", 1)] }
      failure (Result.member "declined") (some (path% warehouse))
    return Result.member "complete"

def durable := { reserve "partitions/reserve" .awaitAll with durability := .required }
def fast := { reserve "partitions/fast" .failFast with durability := .required }
def api : Api where
  name := "partitions"
  endpoints := [.jsonLines "reserveQuote" durable, .jsonLines "reserveFast" fast]
def app : Application := { service with
  id := "partitions/service", revision := 4, workflows := [reserveLine, durable, fast], apis := [api] }

def deployment := realize app { localInfra with
  id := "partitions/deployment"
  revision := 3
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty

-- A different definition under the same child identity must fail linking.
private def changed : Workflow OrderLine ChildResult :=
  workflow "partitions/line" 1 fun item => do
    require call putBack(item.sku) { quantity := item.units } else abort .unavailable
    return .reserved

#guard !({ app with workflows := [durable, fast, changed] } : Application).checkLinks.isOk
#guard ({ app with workflows := [durable, fast, reserveLine] } : Application).checkLinks.isOk
end PartitionedStock

def main : IO Unit := PartitionedStock.deployment.exportVerified
