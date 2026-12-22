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
    requireBound response.quote.approved && (response.lines |>.length) == 1 &&
      atRow(response.lines, 0, sku) == item.sku &&
      (response.lines |>.all (·.units >= 1)) &&
      (response.lines |>.map (·.units) |>.sum) == response.quote.quantity else .declined
    forward takeStock(item.sku) { quantity := response.lines |>.map (fun line => line.units) |>.sum } else .declined
    return .complete

/-- Check the total for positive lines only. Zero-quantity placeholders
and credits are excluded, and duplicate positive lines count separately. -/
def validateQuote : Workflow Input Result :=
  workflow "quoted/validate" 1 fun _item => do
    let response ← requestRecord inspect Reply else fail .refused
    let total := bound% (
      response.lines
      |>.filter (·.units >= 1)
      |>.map (·.units)
      |>.sum)
    requireBound response.quote.approved && response.quote.quantity >= 1 &&
      expr(total) == response.quote.quantity else .declined
    return .complete

def validateDurable := { validateQuote with durability := .required }
def durable := { reserve with durability := .required }
def api : Api where
  name := "quoted"
  endpoints := [.jsonLines "reserveQuote" durable, .jsonLines "validateQuote" validateDurable]

def app : Application := { service with
  id := "quoted/service", revision := 3, workflows := [durable, validateDurable], apis := [api] }

def deployment := realize app { localInfra with
  id := "quoted/deployment"
  revision := 3
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
-- Empty collections must bypass the extrema. The item binder may read
-- fields and combine them with constants in the shared scalar language.
private def rangeCheck : Workflow Input Result :=
  workflow "quoted/range" 1 fun _item => do
    let response ← requestRecord inspect Reply else fail .refused
    let lines := collection% response.lines
    let positive := bound% (lines |>.filter (·.units >= 1))
    requireBound (positive |>.any (fun line => line.units >= 1)) &&
      (positive |> map (fun line => line.units + 1) |> minimum) <=
      (positive |>.map (·.units) |>.maximum) else .declined
    return .complete

-- Check lowering independently of runtime tests and pinned deployments.
example (response : Workflow.ResultRef Reply) :
    bound% (response.lines |>.map (·.units) |>.sum) =
    bound% (sumOf(response.lines, _line => _line.units)) := rfl

example (response : Workflow.ResultRef Reply) :
    bound% (response.lines |>.filter (·.units >= 1) |>.filter (·.sku == "A") |>.length) =
    bound% (response.lines |> filter (fun _x => 1 <= _x.units && _x.sku == "A") |> length) := rfl

example (_response : Workflow.ResultRef Reply) : True := by
  fail_if_success
    let _ := bound% (_response.lines |>.filter (·.units) |>.length)
  fail_if_success
    let _ := bound% (_response.lines |>.map (·.sku) |>.sum)
  fail_if_success
    let _ := bound% (_response.lines |>.any (·.missing))
  trivial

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
