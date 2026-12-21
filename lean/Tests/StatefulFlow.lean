import Examples.Receivers
import Examples.Shared.RunningDemand

namespace Restock
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax

/-- The definition is shared, while checkpoints belong to each subscription. -/
def totals := runningDemand.events StockReserved takeStock

def recordTotals := flow "restock/totals" 1 from totals as sample
  to recordDemand(sample.sku) { units := sample.units, bulk := sample.bulk }
  requires { delivery := .atLeastOnce, settlement := .commandOnce }

private def sibling := flow "restock/sibling" 1 from totals as sample
  to recordDemand(sample.sku) { units := sample.units, bulk := sample.bulk }
  requires { delivery := .atLeastOnce, settlement := .commandOnce }

private def durable : Deployment := { deployment with
  flows := [bindFlow recordTotals (.postgres database), bindFlow sibling (.postgres database)] }

private def check : Except String Bool := do
  let linked ← app.linkFlows [recordTotals, sibling]
  let channel := retainedChannel deployment.infrastructure.processes
  let base := { channel with variants := [retainedVariant] }
  unless (base.assess linked.flows).toOption.any (·.selected?.isNone) do throw "missing gap"
  unless (channel.assess linked.flows).toOption.any (·.selected? == some (withScan retainedVariant)) do
    throw "missing state authority"
  let some route := linked.routes[0]? | throw "missing route"
  let a := reservation 6
  let b := { reservation 9 "other" with occurrence := "b" }
  let c := { reservation 4 with occurrence := "c" }
  let window : Temporal.Window := ⟨0, 20, 20, by decide⟩
  let some rows := (route.prepareDuring window [a,b,a,c]).toOption | throw "simulation failed"
  let .error .checkpointRequired := route.prepare a | throw "implicit seed"
  return rows.map (·.key.origin.occurrence) == #["c"] &&
    (route.prepareDuring window [a, reservation 7]).toOption.isNone &&
    linked.graph.computations.contains runningDemand.ports
#guard check.toOption == some true

#eval durable.exportVerified
end Restock
