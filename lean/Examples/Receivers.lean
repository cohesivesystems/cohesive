import Examples.Benchmark
import Cohesive.Channel

/-! Fulfillment emits two named facts. An independent planning module
reacts to each without adding an endpoint or changing the producer. -/
namespace Restock
open Cohesive Cohesive.Portable Benchmark
open scoped Cohesive.Entity Cohesive.ExpressionSyntax Cohesive.TransitionSyntax Cohesive.WorkflowSyntax

/-- Planning state for an existing SKU, separate from the inventory authority. -/
def Demand := entitySchema "restock/demand" 1 {
  sku : text, partition : text, lastUnits : integer, bulk : flag, requested : flag
} identifiedBy sku partitionedBy partition

open scoped Cohesive.Schema in
/-- Receivers must respect the target's positive quantity refinement. -/
def Sample := schema { units : Units, bulk : flag }

/-- The command can refuse work even after successful payload validation. -/
def Decision := enum "restock/decision" 1 { applied, pending }

/-- Retain the latest sample while no replenishment is pending. -/
def recordDemand : Transition Demand Sample Decision :=
  transition "restock/record" 1 fun demand sample => do
    require demand.requested == false else .pending
    set lastUnits := sample.units
    set bulk := sample.bulk
    return .applied

/-- Request review of an exhausted SKU once. -/
def requestReview : Transition Demand Shape.nil Decision :=
  transition "restock/request" 1 fun demand _ => do
    require demand.requested == false else .pending
    set requested := true
    return .applied

/-- Both commands stay private. -/
def planning := entityModule Demand {
  invariant := transitionExpr% 0 <= entity.lastUnits
  transitions := [recordDemand, requestReview]
}

/-- The workflow calls the item by its own parameter name. -/
def Item := shape { item : text }

/-- Reuse the existing workflow interpreter and rejection continuation. -/
def replenish : Workflow Item Decision :=
  workflow "restock/replenish" 1 fun input => do
    require call requestReview(input.item) {} else .pending
    return .applied

/-- Map a committed fact to a keyed command with a computed classification. -/
def samples := receiver "restock/samples" 1 on StockReserved from takeStock as fact
  call recordDemand(fact.sku) {
    units := fact.quantity,
    bulk := 10 <= fact.quantity
  }
  requires { delivery := .atLeastOnce, recovery := .untilSettled }

/-- Only the conditional depletion publication starts this workflow. -/
def depleted := receiver "restock/depleted" 1 on StockDepleted from takeStock as fact
  start replenish { item := fact.sku }
  requires { delivery := .atLeastOnce, recovery := .untilSettled }

/-- Extend the application privately. Routes are linked before consumption. -/
def app : Application :=
  { service with
    id := "restock/service", revision := 1,
    entities := planning :: service.entities, workflows := replenish :: service.workflows }

/-- Inspect the checked graph and the two portable mappings. -/
def plan := app.linkReceivers [samples, depleted]

end Restock

/-- Print the linked flows, operation identities and admitted projections. -/
def main : IO Unit := do
  let linked ← IO.ofExcept Restock.plan
  IO.println (Lean.toJson linked.routes).pretty
