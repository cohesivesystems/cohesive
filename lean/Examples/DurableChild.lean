import Examples.Shared.LocalInfra

/-! A parent owns one bounded review and distinguishes rejection from failure. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax
open Workflow.Script

namespace Review
def Input := shape { quantity : integer, dueAt : integer }
def ReviewInput := shape { units : integer, dueAt : integer }
def Notice := shape { units : integer, broken : flag, approved : flag }
def ReviewResult := enum "reviews/decision" 1 { approved => "Approved", denied => "Denied", invalid => "Invalid" }
def Result := enum "reviews/result" 1 { confirmed => "Confirmed", declined => "Declined",
  failed => "Failed", cancelled => "Cancelled", terminated => "Terminated", other => "Other" }
def decision : IR.Process.Ref := ⟨"reviews/decide", 1⟩
def review : Workflow ReviewInput ReviewResult := workflow "reviews/review" 1 fun item => do
  awaitMatch retainMs 60000 {
    onSignal "decide" decision as notice : Notice priority 2 when notice.units == item.units => do
      ifBound notice.broken then do
        abort .invalid
      else do
        ifBound notice.approved then do
          return .approved
        else do
          return .denied
    onTimer "expire" item.dueAt priority 3 => do
      return .denied
  }

def child := { review with durability := .required }
def reviewProtocol : ChildProtocol ReviewInput ReviewResult := {
  child, contract := ⟨"reviews/check",1⟩
  mapping := { completed := "decision", failed := "fault", cancelled := "withdrawn", terminated := "cutoff" } }
def submit : Workflow Input Result := workflow "reviews/submit" 1 fun order => do
  invokeProcess reviewProtocol { units := order.quantity + 1, dueAt := order.dueAt } propagate withinMs 60000 {
    completed as result => do
      ifBound isCase(result, .approved) then do
        return .confirmed
      else do
        return .declined
    failed as err => do
      requireBound err.diagnostic == "Invalid" else .other
      return .failed
    cancelled => do return .cancelled
    terminated => do return .terminated
  }

def durable := { submit with durability := .required }
def api : Api where
  name := "orders"
  endpoints := [.jsonLines "start" durable]
def app : Application := { service with
  id := "reviews/service", revision := 1, workflows := [child, durable], apis := [api] }
def deployment := realize app { localInfra with
  id := "reviews/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
#guard app.processModels.isOk

-- A same-revision substitution must not change an already linked call.
private def changed : Workflow ReviewInput ReviewResult :=
  workflow "reviews/review" 1 fun _ => do return .denied
private def replacement := { changed with durability := .required }
#guard !({ app with workflows := [replacement, durable] } : Application).checkLinks.isOk

-- The success binding is nominal. A parent case cannot be used as a child case.
example (result : ChildResult ReviewResult) : True := by
  fail_if_success
    have _ := result.isCase (EnumSchema.member Result "confirmed")
  have _ := result.isCase (EnumSchema.member ReviewResult "approved")
  trivial
end Review

def main : IO Unit := Review.deployment.exportVerified
