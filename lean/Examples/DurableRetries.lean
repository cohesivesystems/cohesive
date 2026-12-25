import Examples.Shared.LocalInfra

/-! Recheck stock on a finite schedule. Each rejection permits one more
attempt only if another deadline remains. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace StockRetry

def Input := shape { sku : text, quantity : integer, retryAt : integer, lastAt : integer }
def Result := enum "retry/result" 1 {
  reserved => "Reserved", unknown => "Unknown", exhausted => "Exhausted" }

def reserve : Workflow Input Result :=
  workflow "retry/reserve" 1 fun item => do
    require exists stockSummary(item.sku) else .unknown
    retry call takeStock(item.sku) { quantity := item.quantity }
      atMost 3 retryAt [item.retryAt, item.lastAt] else .exhausted
    return .reserved

/-- Poll for the item before attempting the command exactly once. -/
def poll : Workflow Input Result :=
  workflow "retry/poll" 1 fun item => do
    retry exists stockSummary(item.sku)
      atMost 3 retryAt [item.retryAt, item.lastAt] else .unknown
    require call takeStock(item.sku) { quantity := item.quantity } else .exhausted
    return .reserved

/-- error: expected 1 to 16 attempts -/
#guard_msgs in
example : Workflow Input Result :=
  workflow "retry/unbounded" 1 fun item => do
    retry exists stockSummary(item.sku) atMost 0 retryAt [] else .unknown
    return .reserved

/-- error: provide one retry time per attempt after the first -/
#guard_msgs in
example : Workflow Input Result :=
  workflow "retry/short" 1 fun item => do
    retry exists stockSummary(item.sku) atMost 3 retryAt [item.retryAt] else .unknown
    return .reserved

def durablePoll := { poll with durability := .required }
def durable := { reserve with durability := .required }
def api : Api where
  name := "retries"
  endpoints := [.jsonLines "reserve" durable, .jsonLines "poll" durablePoll]

def app : Application := { service with
  id := "retry/service", revision := 1, workflows := [durable, durablePoll], apis := [api] }

def deployment := realize app { localInfra with
  id := "retry/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
end StockRetry

def main : IO Unit := StockRetry.deployment.exportVerified
