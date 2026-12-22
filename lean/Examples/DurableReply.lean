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
  workflow "quoted/reserve" 2 fun item => do
    let response ← requestRecord inspect Reply else fail .refused
    requireBound response.quote.approved && rowsOf(response.lines) == 1 &&
      atRow(response.lines, 0, sku) == item.sku &&
      allOf(response.lines, line => 1 <= line.units) &&
      sumOf(response.lines, line => line.units) == response.quote.quantity else .declined
    forward takeStock(item.sku) { quantity := sumOf(response.lines, line => line.units) } else .declined
    return .complete

def durable := { reserve with durability := .required }
def api : Api where
  name := "quoted"
  endpoints := [.jsonLines "reserveQuote" durable]

def app : Application := { service with
  id := "quoted/service", revision := 2, workflows := [durable], apis := [api] }

def deployment := realize app { localInfra with
  id := "quoted/deployment"
  revision := 2
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
-- Empty collections must bypass the extrema. The item binder may read
-- fields and combine them with constants in the shared scalar language.
private def rangeCheck : Workflow Input Result :=
  workflow "quoted/range" 1 fun _item => do
    let response ← requestRecord inspect Reply else fail .refused
    requireBound anyOf(response.lines, line => 1 <= line.units) &&
      minOf(response.lines, line => line.units + 1) <=
      maxOf(response.lines, line => line.units) else .declined
    return .complete

private def badIndex : Workflow Input Result :=
  workflow "quoted/bad-index" 1 fun _item => do
    let response ← requestRecord inspect Reply else fail .refused
    requireBound 1 <= atRow(response.lines, 64, units) else .declined
    return .complete

private def links (w : Workflow Input Result) : Bool :=
  let program : Workflow Input Result := { w with durability := .required }
  ({ app with workflows := [program], apis := [{api with endpoints := [.jsonLines "reserveQuote" program]}] }
    : Application).checkLinks.isOk

#guard links rangeCheck
#guard !links badIndex
end QuotedStock

def main : IO Unit := QuotedStock.deployment.exportVerified
