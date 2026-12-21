import Examples.Shared.LocalInfra
import Cohesive.Channel

/-! Fulfillment emits two named facts. An independent planning module
reacts to each without adding an endpoint or changing the producer. -/
namespace Restock
open Cohesive Cohesive.Portable Benchmark
open scoped Cohesive.RelationSyntax Cohesive.Entity Cohesive.ExpressionSyntax Cohesive.TransitionSyntax Cohesive.WorkflowSyntax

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

/-- Inspect the result without publishing either planning command. -/
def demand := query Demand "restock/status" 1 {
  select { lastUnits := entity.lastUnits, bulk := entity.bulk, requested := entity.requested }
}

/-- Both commands stay private. -/
def planning := entityModule Demand {
  invariant := transitionExpr% 0 <= entity.lastUnits
  transitions := [recordDemand, requestReview]
  queries := [demand]
}

/-- The workflow calls the item by its own parameter name. -/
def Item := shape { item : text }

/-- Reuse the existing workflow interpreter and rejection continuation. -/
def replenish : Workflow Item Decision :=
  workflow "restock/replenish" 1 fun input => do
    require call requestReview(input.item) {} else .pending
    return .applied

/-- Read only publications from the inventory reservation command. -/
def reservationEvents := StreamRelation.events StockReserved takeStock

/-- Exclude a non-stock SKU and compute a reusable demand classification. -/
def classifyDemand := relation fun fact : StockReserved.fields => {
  where (fact.sku == "NONSTOCK") == false
  select { sku := fact.sku, units := fact.quantity, bulk := 10 <= fact.quantity }
}

/-- The same classification is available for temporal and snapshot queries. -/
def demandSamples := reservationEvents.through classifyDemand

/-- The destination sees just the selected fields. -/
def samples := flow "restock/samples" 1
  from reservationEvents through classifyDemand as sample
  to recordDemand(sample.sku) { units := sample.units, bulk := sample.bulk }
  requires { delivery := .atLeastOnce, settlement := .commandOnce }

/-- Project depletion facts into the workflow request shape. -/
def depletionRequests := relation {
  from fact in (StreamRelation.events StockDepleted takeStock)
  select { item := fact.sku }
}

/-- Only the conditional depletion publication starts this workflow. -/
def depleted := flow "restock/depleted" 1 from depletionRequests to replenish
  requires { delivery := .atLeastOnce, settlement := .admissionOnce }

/-- Extend the application privately. Routes are linked before consumption. -/
def app : Application :=
  { service with
    id := "restock/service", revision := 1,
    entities := planning :: service.entities, workflows := replenish :: service.workflows }

/-- Inspect the checked graph and the two portable mappings. -/
def plan := app.linkFlows [samples, depleted]

open Cohesive.Temporal in
/-- A reservation occurrence with stable identity for replay and conflict tests. -/
def reservation (quantity : Int) (key := "SKU") (revision := takeStock.revision) : Occurrence :=
  ⟨⟨app.id, app.revision⟩, app.partition, "event-1", ⟨10, 12⟩,
    .published StockReserved (some ⟨takeStock.id, revision⟩), (key, quantity, ())⟩

open Cohesive.Infra Cohesive.Storage

/-- Enroll the SKUs that participate in planning and initialize their counters. -/
private def planningImport := dataImport {
  sources { planning : collection (shape { sku : text }) }
  seed Demand from planning as item {
    sku := item.sku
    lastUnits := 0
    bulk := false
    requested := false
  }
}

/-- Operators tune the planning worker independently of both declarations. -/
def planningWorker : FlowExecution := {
  batchSize := 16, idleMs := 50, retryMs := 25, maxRetryMs := 1000 }

/-- Bind both private destinations to the same durable authority. Only the
source command and the planning status need local test endpoints. -/
def deployment := realize
  { app with apis := { name := "planning", endpoints := [
      .jsonLines "take" takeStock, .jsonLines "demand" demand,
      .get "planningStatus" "/planning/{id}" demand ] } :: app.apis }
  { localInfra with
    id := "restock/local", imports := fulfillmentImport ++ planningImport,
    processes := .postgres database, admission := { capacity := 1000 } }
  (flows := [
    bindFlow samples (.postgres database) planningWorker,
    bindFlow depleted (.postgres database) ])

#guard deployment.assurance.isOk
#guard deployment.executionPlans.toOption.any fun plans =>
  plans.length == 2 && plans.all (fun p =>
    p.authority == database.connection && p.confirmation?.isNone &&
    p.delivery == [.acquire, .compute, .commit])
-- Keep imports identical when checking a channel without durable admission.
#guard (realize app { localInfra with imports := deployment.infrastructure.imports }
  (flows := [bindFlow depleted (.postgres database)])).assurance.toOption.isNone

private def feedback := flow "restock/cycle" 1 from demandSamples as sample
  to takeStock(sample.sku) { quantity := sample.units }
  requires { delivery := .atLeastOnce }

#guard ({ deployment with flows := [bindFlow feedback (.postgres database)] } : Deployment).assurance.toOption.isNone

end Restock

/-- Export the durable deployment, or inspect the linked routes with `--inspect` or their delivery steps with `--execution`. -/
def main (args : List String) : IO Unit := do
  if args == ["--execution"] then
    return ← IO.println (Lean.toJson (← IO.ofExcept Restock.deployment.executionPlans)).pretty
  if args != ["--inspect"] then return ← Restock.deployment.exportVerified
  let d := Restock.deployment
  let plans ← IO.ofExcept d.flowPlans
  let linked ← IO.ofExcept (d.application.linkFlows (d.flows.map (·.flow)))
  let shared := linked.routes.size > 1
  let mut decisions := #[]
  for route in linked.routes, binding in plans do
    decisions := decisions.push (Lean.Json.mkObj [
      ("route", Lean.toJson route),
      ("required", Lean.toJson (Cohesive.Channel.required route.flow shared)),
      ("execution", Lean.toJson binding.execution),
      ("realization", Lean.toJson binding.realization)])
  IO.println (Lean.Json.arr decisions).pretty
