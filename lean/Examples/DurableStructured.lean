import Examples.Shared.LocalInfra

/-! Use a recorded stock projection and a command decision across durable waits. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace StructuredStock

def Input := shape { sku : text, keep : integer, dueAt : integer, verifyAt : integer }
def Result := enum "structuredStock/result" 1 {
  complete => "Complete", missing => "Missing", declined => "Declined" }

def reserve : Workflow Input Result :=
  workflow "structuredStock/reserve" 1 fun item => do
    let stock ← captureRecord exists stockSummary(item.sku) else .missing
    sleepUntil item.dueAt
    requireBound stock.sku == item.sku && item.keep <= stock.available else .declined
    let decision ← captureRecord call takeStock(item.sku) {
      quantity := stock.available - item.keep } else .missing
    sleepUntil item.verifyAt
    requireBound decision.applied && decision.outcome == "Reserved" else .declined
    return .complete

def durable := { reserve with durability := .required }
def api : Api where
  name := "structuredStock"
  endpoints := [.jsonLines "reserveStock" durable]

def app : Application := { service with
  id := "structuredStock/service", revision := 1, workflows := [durable], apis := [api] }

def deployment := realize app { localInfra with
  id := "structuredStock/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty

-- Legacy scalar names can participate in the same checked expressions.
private def scalarExample : Workflow Input Result :=
  workflow "structuredStock/scalar" 1 fun item => do
    capture available := available from exists stockSummary(item.sku) else .missing
    sleepUntil item.dueAt
    requireBound item.keep <= available else .declined
    sleepUntil item.verifyAt
    forward takeStock(item.sku) { quantity := if item.keep == 0 then available else available - item.keep } else .declined
    return .complete

private def links (w : Workflow Input Result) : Bool :=
  let program : Workflow Input Result := { w with durability := .required }
  ({ app with workflows := [program], apis := [{api with endpoints := [.jsonLines "reserveStock" program]}] }
    : Application).checkLinks.isOk

#guard links scalarExample

-- A valid field path can still have the wrong type for a command.
private def wrongType : Workflow Input Result :=
  workflow "structuredStock/mismatch" 1 fun item => do
    let stock ← captureRecord exists stockSummary(item.sku) else .missing
    sleepUntil item.dueAt
    requireBound item.keep <= stock.available else .declined
    sleepUntil item.verifyAt
    forward takeStock(item.sku) { quantity := stock.sku } else .declined
    return .complete

#guard !links wrongType
end StructuredStock

def main : IO Unit := StructuredStock.deployment.exportVerified
