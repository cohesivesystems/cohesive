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

/-- Each reservation waits for its own approval. Only the confirmed
continuation may issue the command. -/
def Approval := shape { sku : text, units : integer, dueAt : integer }
def ApprovalLine := shape { id : text, line : object Approval }
def ApprovalReply := shape { lines : collection ApprovalLine }
def confirmed : IR.Process.Ref := ⟨"partitions/confirmed", 1⟩

def approve : Workflow Approval ChildResult :=
  workflow "partitions/approve" 1 fun item => do
    await confirmed until item.dueAt retainMs 60000 else fail .unavailable
    require call takeStock(item.sku) { quantity := item.units } else abort .unavailable
    return .reserved

def owned := { approve with durability := .required }
def reviewRequest := { inspect with contract := ⟨"partitions/review", 1⟩ }
def review (name : String) (failure : IR.Process.PartitionFailure) : Workflow Input Result :=
  Workflow.Script.workflowOf name 1 location% do
    let response ← requestRecord reviewRequest
      ApprovalReply else fail .refused
    Workflow.Script.forEachPartition (collection% response.lines) (path% id) owned
      (.field (path% line)) (ChildResult.member "reserved") (ChildResult.member "unavailable")
      { maximumItems := 8, maximumStartsPerActivation := 2, maximumParallelism := 2 }
      failure (Result.member "declined")
    return Result.member "complete"

def cleanup : IR.Process.Child where
  process := ⟨"partitions/cleanup", 1⟩
  contract := ⟨"partitions/cancel", 1⟩
  returned := "acknowledged"
  failed := "rejected"

def reviewAllBase := { review "partitions/review-all" .awaitAll with durability := .required }
def reviewAll := reviewAllBase.onCancellation cleanup 60000
def reviewFast := { review "partitions/review-fast" .failFast with durability := .required }

def durable := { reserve "partitions/reserve" .awaitAll with durability := .required }
def fast := { reserve "partitions/fast" .failFast with durability := .required }
def api : Api where
  name := "partitions"
  endpoints := [.jsonLines "reserveQuote" durable, .jsonLines "reserveFast" fast,
    .jsonLines "reviewAll" reviewAll, .jsonLines "reviewFast" reviewFast]
def app : Application := { service with
  id := "partitions/service", revision := 6, workflows := [reserveLine, durable, fast, reviewAll, reviewFast, owned], apis := [api] }

def deployment := realize app { localInfra with
  id := "partitions/deployment"
  revision := 5
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty

private def links (parent : Workflow Input Result) : Bool :=
  let endpoints : Api := {api with endpoints := [.jsonLines "reviewAll" parent]}
  ({app with workflows := [owned, parent], apis := [endpoints]} : Application).checkLinks.isOk

#guard links reviewAll
#guard !links (reviewAllBase.onCancellation cleanup 0)
#guard !links (reviewAllBase.onCancellation cleanup (IR.Process.maxFinalizerMs + 1))
#guard !links (reviewAllBase.onCancellation {cleanup with cancellation := .detach} 5000)

-- A different definition under the same child identity must fail linking.
private def changed : Workflow OrderLine ChildResult :=
  workflow "partitions/line" 1 fun item => do
    require call putBack(item.sku) { quantity := item.units } else abort .unavailable
    return .reserved

#guard !({ app with workflows := [durable, fast, changed, owned, reviewAll, reviewFast] } : Application).checkLinks.isOk
#guard ({ app with workflows := [durable, fast, reserveLine, owned, reviewAll, reviewFast] } : Application).checkLinks.isOk
end PartitionedStock

def main : IO Unit := PartitionedStock.deployment.exportVerified
