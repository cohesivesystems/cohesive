import Examples.Shared.LocalInfra

/-! Carry an inspection receipt and compare the actual stock observed
before each inspection. A rejected reservation ends the recurrence. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace Inspection

def Input := shape { sku : text, priorTicket : text }
def Result := enum "inspection/result" 1 {
  complete => "Complete", missing => "Missing", declined => "Declined",
  exhausted => "Exhausted", stalled => "Stalled" }

def inspect : Workflow.Request where
  contract := ⟨"inspection/request", 1⟩
  receipt := ⟨"inspection/ticket", 1⟩
  scope := "inspect"
  accepted := "accepted"
  refused := "refused"

def policy (item : Workflow.Input Input) : IR.Process.Recurrence where
  continueWhen := {binding := "reserved"}
  progress := {binding := "remaining"}
  progressContract := ⟨"inspection/units", 1⟩
  maxOccurrences := 4
  maxUnchanged := 0
  state := some {
    initial := policyField% item.priorTicket
    next := {binding := "ticket"}
    output := ⟨"lastTicket", inspect.receipt⟩ }

def reserve : Workflow Input Result :=
  workflow "inspection/reserve" 1 fun item => do
    iterate acrossActivations (policy item) exhausted .exhausted stalled .stalled do
      capture remaining := available from exists stockSummary(item.sku) else .missing
      capture ticket := request inspect else fail .declined
      capture reserved := applied from call takeStock(item.sku) { quantity := 1 } else .missing
    return .complete

def durable := { reserve with durability := .required }
def api : Api where
  name := "inspection"
  endpoints := [.jsonLines "inspectStock" durable]

def app : Application := { service with
  id := "inspection/service", revision := 1, workflows := [durable], apis := [api] }

def deployment := realize app { localInfra with
  id := "inspection/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
end Inspection

def main : IO Unit := Inspection.deployment.exportVerified
