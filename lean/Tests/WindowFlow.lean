import Examples.Receivers
import Examples.Shared.WindowedDemand

namespace Restock
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.TransitionSyntax Cohesive.Entity

open scoped Cohesive.Schema in
private def Timed := schema { quantity : Units, occurredMs : integer }

private def reserveAt : Transition InventoryItem Timed ReserveResult [ReservedAt] :=
  transition "restock/take-at" 1 fun item cmd => do
    require 0 <= cmd.occurredMs && cmd.quantity <= item.available else .insufficient
    set available := item.available - cmd.quantity
    publish ReservedAt { sku := item.sku, quantity := cmd.quantity, occurredMs := cmd.occurredMs }
    return .reserved

private def timedInventory := entityModule InventoryItem {
  invariant := stock.invariant
  transitions := [takeStock, putBack, reserveAt]
  queries := [stockSummary]
}

private def timedApp : Application := { deployment.application with
  entities := [planning, orders, timedInventory, reservations]
  apis := { name := "timed", endpoints := [.jsonLines "takeAt" reserveAt] } :: deployment.application.apis }

private def perMinute := minuteDemand.events ReservedAt reserveAt

private def recordMinute := flow "restock/minutes" 1 from perMinute as sample
  to recordDemand(sample.sku) { units := sample.units, bulk := sample.bulk }
  requires { delivery := .atLeastOnce, settlement := .commandOnce }

private def sibling := flow "restock/audit" 1 from perMinute as sample
  to recordDemand(sample.sku) { units := sample.units, bulk := sample.bulk }
  requires { delivery := .atLeastOnce, settlement := .commandOnce }

private def durable : Deployment := { deployment with
  application := timedApp
  flows := [bindFlow recordMinute (.postgres database), bindFlow sibling (.postgres database)] }

#guard (timedApp.linkFlows [recordMinute]).toOption.any fun linked =>
  let channel := retainedChannel deployment.infrastructure.processes
  let legacy := { channel with variants := [withScan retainedVariant] }
  (legacy.assess linked.flows).toOption.any (·.selected?.isNone) &&
    (channel.assess linked.flows).toOption.any (·.selected? == some (withWindows retainedVariant))

#eval durable.exportVerified
end Restock
