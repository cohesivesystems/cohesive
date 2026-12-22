import Examples.Shared.LocalInfra

/-! Bind a quote returned by an external service. The opaque receipt is
independent of the quote and is never exposed to expression evaluation. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace QuotedStock

def Input := shape { sku : text }
def Line := shape { sku : text, units : integer }
def Quote := shape { quantity : integer, approved : flag }
def Reply := shape { quote : object Quote, lines : collection Line }
def Result := enum "quoted/result" 1 {
  complete => "Complete", declined => "Declined", refused => "Refused" }

def inspect : Workflow.Request where
  contract := ⟨"quoted/inspect", 1⟩
  receipt := ⟨"quoted/ticket", 1⟩
  scope := "quote"
  accepted := "accepted"
  refused := "refused"

def reserve : Workflow Input Result :=
  workflow "quoted/reserve" 1 fun item => do
    let response ← requestRecord inspect Reply else fail .refused
    requireBound response.quote.approved && rowsOf(response.lines) == 1 &&
      1 <= response.quote.quantity else .declined
    forward takeStock(item.sku) { quantity := response.quote.quantity } else .declined
    return .complete

def durable := { reserve with durability := .required }
def api : Api where
  name := "quoted"
  endpoints := [.jsonLines "reserveQuote" durable]

def app : Application := { service with
  id := "quoted/service", revision := 1, workflows := [durable], apis := [api] }

def deployment := realize app { localInfra with
  id := "quoted/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
end QuotedStock

def main : IO Unit := QuotedStock.deployment.exportVerified
