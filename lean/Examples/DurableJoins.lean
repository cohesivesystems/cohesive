import Examples.Shared.LocalInfra

/-! Bounded branch groups in a durable PostgreSQL workflow. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace StockChecks
def Input := shape { first : text, second : text, third : text }
def Result := enum "checks/result" 1 { ready => "Ready", unavailable => "Unavailable" }

/-- A quorum may skip later observations. -/
def quorum : Workflow Input Result :=
  workflow "checks/quorum" 1 fun item => {
    parallel required 2 limit 2 cancelRemaining {
      a := { exists stockSummary(item.first) }
      b := { exists stockSummary(item.second) }
      c := { exists stockSummary(item.third) }
    } else return .unavailable
    return .ready
  }

def anyStock : Workflow Input Result :=
  workflow "checks/any" 1 fun item => {
    parallel any limit 2 awaitRemaining {
      a := { exists stockSummary(item.first) }
      b := { exists stockSummary(item.second) }
      c := { exists stockSummary(item.third) }
    } else return .unavailable
    return .ready
  }

def checkAll : Workflow Input Result :=
  workflow "checks/all" 1 fun item => {
    parallel all limit 2 failFast {
      a := { exists stockSummary(item.first) }
      b := { exists stockSummary(item.second) exists stockSummary(item.third) }
    } else return .unavailable
    return .ready
  }

/-- Independent reservations. Both commands run even if one is rejected.
    The result reports whether both succeeded. No rollback is implied. -/
def reserveBoth : Workflow (shape { first : text, second : text, quantity : integer }) Result :=
  workflow "checks/reserve" 1 fun item => {
    parallel all limit 2 awaitRemaining {
      a := { exists stockSummary(item.first) call takeStock(item.first) { quantity := item.quantity } }
      b := { exists stockSummary(item.second) call takeStock(item.second) { quantity := item.quantity } }
    } else return .unavailable
    return .ready
  }

/-- A completed join can gate an external approval. A second join runs
after the receipt returns, with independent task slots. -/
def inspectRequest : Workflow.Request where
  contract := ⟨"checks/inspect", 1⟩
  receipt := ⟨"checks/inspection", 1⟩
  scope := "inspection"
  accepted := "accepted"
  refused := "refused"

def inspect : Workflow Input Result :=
  workflow "checks/inspect-stock" 1 fun item => do
    parallel any limit 2 cancelRemaining {
      a := { exists stockSummary(item.first) }
      b := { exists stockSummary(item.second) }
    } else .unavailable
    let _ticket ← request inspectRequest else fail .unavailable
    parallel all limit 2 awaitRemaining {
      a := { exists stockSummary(item.first) }
      c := { exists stockSummary(item.third) }
    } else .unavailable
    return .ready

def durable {i : Schema} (w : Workflow i Result) := { w with durability := .required }
def api : Api where
  name := "checks"
  endpoints := [
    .jsonLines "inspect" (durable inspect),
    .jsonLines "quorum" (durable quorum), .jsonLines "anyStock" (durable anyStock),
    .jsonLines "checkAll" (durable checkAll), .jsonLines "reserveBoth" (durable reserveBoth) ]

def app : Application := { service with
  id := "checks/service", revision := 1,
  workflows := [durable inspect, durable quorum, durable anyStock, durable checkAll, durable reserveBoth], apis := [api] }

def deployment := realize app { localInfra with
  id := "checks/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
end StockChecks

def main : IO Unit := StockChecks.deployment.exportVerified
