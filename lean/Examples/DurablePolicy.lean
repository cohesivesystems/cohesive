import Examples.Shared.LocalInfra

/-! Reserve increasing quantities. Each decision uses the stock observed
before this reservation and the quantity carried into the current pass. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace IncreasingStock

def Input := shape { sku : text, offset : integer, ceiling : integer }
def Result := enum "increasing/result" 1 {
  complete => "Complete", missing => "Missing", declined => "Declined",
  exhausted => "Exhausted", stalled => "Stalled" }

def reserve : Workflow Input Result :=
  workflow "increasing/reserve" 1 fun item => do
    let policy : IR.Process.Recurrence := {
      state := some {
        initial := policyExpr% (item.offset + 1)
        next := policyExpr% (units + 1)
        output := ⟨"units", ⟨"scalar/integer", 1⟩⟩ }
      continueWhen := policyExpr% (units + 1 <= item.ceiling && units + 1 <= remaining - units)
      progress := policyExpr% (remaining - units)
      progressContract := ⟨"scalar/integer", 1⟩
      maxOccurrences := 2
      maxUnchanged := 0 }
    iterate acrossActivations policy exhausted .exhausted stalled .stalled do
      capture remaining := available from exists stockSummary(item.sku) else .missing
      requireBound 1 <= units && units <= remaining else .declined
      forward takeStock(item.sku) { quantity := units } else .declined
    return .complete

def durable := { reserve with durability := .required }
def api : Api where
  name := "increasing"
  endpoints := [.jsonLines "reserveStock" durable]

def app : Application := { service with
  id := "increasing/service", revision := 1, workflows := [durable], apis := [api] }

def deployment := realize app { localInfra with
  id := "increasing/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
end IncreasingStock

def main : IO Unit := IncreasingStock.deployment.exportVerified
