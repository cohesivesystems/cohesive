import Examples.Shared.LocalInfra

/-! A review returns an entire quote. A second child computes a summary from the selected lines. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax
open Workflow.Script

namespace ChildRecords
def Input := shape { orderId : text, dueAt : integer }
def Header := shape { orderId : text, approved : flag }
def Line := shape { sku : text, units : integer }
def Quote := shape { header : object Header, lines : collection Line }
def Review := shape { header : object Header, lines : collection Line, count : integer }
def Amount := shape { units : integer }
def Summary := shape { total : integer, billable : flag }
def ReviewExit := enum "quote/exit" 1 { ready => "Ready", expired => "Expired" }
def PriceExit := enum "quote/priced" 1 { done => "Done" }
def Result := enum "quote/result" 1 { accepted => "Accepted", declined => "Declined",
    failed => "Failed", cancelled => "Cancelled", terminated => "Terminated" }

def offer : IR.Process.Ref := ⟨"quote/offer", 1⟩
def revised : IR.Process.Ref := ⟨"quote/revised", 1⟩
def quotation : RecordResult := { contract := ⟨"quote/details", 2⟩, row := Review }
def summary : RecordResult := { contract := ⟨"quote/summary", 1⟩, row := Summary }
def review : Workflow Input ReviewExit := workflow "quote/review" 1 fun item => do
  awaitMatch retainMs 60000 {
    onSignal "quote" offer as notice : Quote priority 1 when notice.header.orderId == item.orderId => do
      completeWith quotation .ready {
        header := notice.header, lines := notice.lines, count := rowsOf(notice.lines) }
    onSignal "revised" revised as updated : Review priority 2 when updated.header.orderId == item.orderId => do
      completeWith quotation .ready updated
    onTimer "expire" item.dueAt priority 3 => do
      abort .expired
  }
def price : Workflow Amount PriceExit := workflow "quote/price" 1 fun amount => do
  completeWith summary .done { total := amount.units + 2, billable := amount.units >= 1 }

def mapping : IR.Process.ChildMapping := ⟨"success", "fault", "stopped", "timeout"⟩
def inspectQuote : ChildProtocol Input ReviewExit := {
  child := {review with durability := .required}, contract := ⟨"quote/inspect", 1⟩, mapping,
  result? := some quotation }
def compute : ChildProtocol Amount PriceExit := {
  child := {price with durability := .required}, contract := ⟨"quote/compute", 1⟩, mapping,
  result? := some summary }

def submit : Workflow Input Result := workflow "quote/submit" 1 fun order => do
  invokeProcess inspectQuote { orderId := order.orderId, dueAt := order.dueAt } propagate withinMs 60000 {
    completed as quote => do
      requireBound quote.header.approved && quote.count == rowsOf(quote.lines) else .declined
      invokeProcess compute { units := sumOf(quote.lines, line => line.units) } propagate withinMs 10000 {
        completed as invoice => do
          requireBound invoice.billable && invoice.total <= 10 else .declined
          return .accepted
        failed as _err => do return .failed
        cancelled => do return .cancelled
        terminated => do return .terminated
      }
    failed as _err => do return .failed
    cancelled => do return .cancelled
    terminated => do return .terminated
  }

def Decision := enum "quote/decision" 1 { accepted => "Accepted", declined => "Declined", failed => "Failed" }
/-- Two reviews must agree. A third outstanding registration closes on quorum. -/
def compareQuotes : Workflow Input Decision := workflow "quote/compare" 1 fun order => do
  forkRecords inspectQuote quotation [
    "west" { orderId := order.orderId, dueAt := order.dueAt },
    "east" { orderId := order.orderId, dueAt := order.dueAt },
    "north" { orderId := order.orderId, dueAt := order.dueAt }]
    required 2 withinMs 60000 {
      joined as selected => do
        requireBound rowsOf(selected.winners) == 2 &&
          atRow(selected.winners, 0, Result.count) == atRow(selected.winners, 1, Result.count) else .declined
        return .accepted
      failed => do return .failed
    }

/-- Any selects a single record. Only the successful edge can inspect it. -/
def firstQuote : Workflow Input Decision := workflow "quote/first" 1 fun order => do
  raceRecord inspectQuote quotation [
    "west" { orderId := order.orderId, dueAt := order.dueAt },
    "east" { orderId := order.orderId, dueAt := order.dueAt }]
    withinMs 60000 {
      joined as winner => do
        requireBound winner.Result.header.approved else .declined
        return .accepted
      failed => do return .failed
    }

def Estimate := shape { orderId : text, dueAt : integer, units : integer }

/-- A remote review supplies lines. The local pricing workflow supplies a
summary. Compare both totals after applying the fixed two-unit fee. -/
def crossCheck : Workflow Estimate Decision := workflow "quote/check" 1 fun order => do
  forkRecords summary [
    "review" inspectQuote { orderId := order.orderId, dueAt := order.dueAt } as quote =>
      { total := sumOf(quote.lines, line => line.units) + 2, billable := quote.header.approved },
    "price" compute { units := order.units } as invoice =>
      { total := invoice.total, billable := invoice.billable }]
    required 2 withinMs 60000 {
      joined as selected => do
        requireBound atRow(selected.winners, 0, Result.billable) &&
          atRow(selected.winners, 1, Result.billable) &&
          atRow(selected.winners, 0, Result.total) == atRow(selected.winners, 1, Result.total) else .declined
        return .accepted
      failed => do return .failed
    }

/-- Use the earliest successful estimate. A late review cannot change it. -/
def firstEstimate : Workflow Estimate Decision := workflow "quote/estimate" 1 fun order => do
  raceRecord summary [
    "review" inspectQuote { orderId := order.orderId, dueAt := order.dueAt } as quote =>
      { total := quote.count + 2, billable := quote.header.approved },
    "price" compute { units := order.units } as invoice =>
      { total := invoice.total, billable := invoice.billable }]
    withinMs 60000 {
      joined as selected => do
        requireBound selected.Result.billable && selected.Result.total <= 10 else .declined
        return .accepted
      failed => do return .failed
    }

def checkDurable := {crossCheck with durability := .required}
def estimateDurable := {firstEstimate with durability := .required}
def firstDurable := {firstQuote with durability := .required}
def compareDurable := {compareQuotes with durability := .required}
def durable := { submit with durability := .required }
def api : Api where
  name := "quotes"
  endpoints := [.jsonLines "submitQuote" durable, .jsonLines "compareQuotes" compareDurable,
    .jsonLines "firstQuote" firstDurable, .jsonLines "crossCheck" checkDurable,
    .jsonLines "firstEstimate" estimateDurable]
def app : Application := { service with
  id := "quote/service", revision := 1, workflows := [durable, inspectQuote.child, compute.child, compareDurable, firstDurable,
    checkDurable, estimateDurable], apis := [api] }
def deployment := realize app { localInfra with
  id := "quote/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
#guard app.processModels.isOk

-- The same field layout under a different revision is a different contract.
private def stale := { inspectQuote with
  result? := some {quotation with contract := ⟨"quote/details", 1⟩} }
private def invalid : Workflow Input Result := workflow "quote/stale" 1 fun order => do
  invokeProcess stale { orderId := order.orderId, dueAt := order.dueAt } propagate withinMs 1000 {
    completed as value => do
      requireBound value.header.approved else .declined
      return .accepted
    failed as _err => do return .failed
    cancelled => do return .cancelled
    terminated => do return .terminated
  }
private def invalidApp : Application :=
  let parent : Workflow Input Result := {invalid with durability := .required}
  {app with
    workflows := [inspectQuote.child, parent],
    apis := [{api with endpoints := [.jsonLines "check" parent]}]}
#guard (match invalidApp.checkLinks with | .error e => e.contains "child completion disagrees" | _ => false)
end ChildRecords

def main : IO Unit := ChildRecords.deployment.exportVerified
