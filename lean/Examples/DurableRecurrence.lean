import Examples.Shared.LocalInfra

/-! A single reusable body. A rejected reservation stops the process.
These examples exercise the policy boundaries with small explicit budgets. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace Replenishment

def Input := shape { sku : text, enabled : flag, afterFirst : flag }
def Result := enum "recurrence/result" 1 {
  complete => "Complete", declined => "Declined",
  exhausted => "Exhausted", stalled => "Stalled" }

/-- The first decision sees enabled. Later decisions see afterFirst. -/
def policy (item : Workflow.Input Input) (maximum unchanged : Nat) : IR.Process.Recurrence where
  continueWhen := { binding := "active" }
  progress := { binding := "active" }
  progressContract := ⟨"replenishment/active", 1⟩
  maxOccurrences := maximum
  maxUnchanged := unchanged
  state := some {
    initial := policyField% item.enabled
    next := policyField% item.afterFirst
    output := ⟨"active", ⟨"replenishment/active", 1⟩⟩ }

def reserve (name : String) (maximum unchanged : Nat) : Workflow Input Result :=
  workflow name 1 fun item => do
    iterate acrossActivations (policy item maximum unchanged) exhausted .exhausted stalled .stalled do
      require exists stockSummary(item.sku) else .declined
      require call takeStock(item.sku) { quantity := 1 } else .declined
    return .complete

def bounded := { reserve "recurrence/bounded" 2 1 with durability := .required }
def guarded := { reserve "recurrence/guarded" 4 1 with durability := .required }

/-- Stateless entry tests enabled before scheduling any stock read. -/
def watch : Workflow Input Result :=
  workflow "recurrence/watch" 1 fun item => do
    Workflow.Script.repeatAcrossActivation {
        continueWhen := policyField% item.enabled
        progress := policyField% item.afterFirst
        progressContract := ⟨"replenishment/active", 1⟩
        maxOccurrences := 3, maxUnchanged := 0 }
        (Result.member "exhausted") (Result.member "stalled") do
      require exists stockSummary(item.sku) else .declined
    return .complete

def monitor := { watch with durability := .required }

example (item : Workflow.Input Input) : (policy item 2 1).decide false 2 1 true = .completed := by rfl
example (item : Workflow.Input Input) : (policy item 2 1).decide true 2 1 true = .exhausted := by rfl
example (item : Workflow.Input Input) : (policy item 4 1).decide true 1 0 true = .again 2 1 := by rfl
example (item : Workflow.Input Input) : (policy item 4 1).decide true 2 1 true = .stalled := by rfl
example (item : Workflow.Input Input) : (policy item 4 1).decide true 2 1 false = .again 3 0 := by rfl

def api : Api where
  name := "replenishment"
  endpoints := [.jsonLines "bounded" bounded, .jsonLines "guarded" guarded, .jsonLines "watch" monitor]

def app : Application := { service with
  id := "recurrence/service", revision := 1, workflows := [bounded, guarded, monitor], apis := [api] }

def deployment := realize app { localInfra with
  id := "recurrence/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
#guard bounded.continuations.length == 4 && guarded.continuations.length == 4
end Replenishment

def main : IO Unit := Replenishment.deployment.exportVerified
