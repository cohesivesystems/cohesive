import Examples.Reassignment

/-! Two physical interpretations of the same private reassignment flow.
Emit one verified deployment per line for the isolated PostgreSQL suite. -/
namespace FlowChanges
open Cohesive Cohesive.Portable Cohesive.Infra Picking Remainder
open scoped Cohesive.RelationSyntax Cohesive.WorkflowSyntax Cohesive.ExpressionSyntax

private def lines := catalog [Line]
private def source := relation lines fun p : Benchmark.Key => {
  from l in Line where l.order_id == p.orderId
  select { line := l.id }
}
private def byOrder := CatalogQuery.mk "warehouse/by-order" 1 location% source

private def inspectOrder : Workflow Benchmark.Key Lookup :=
  workflow "warehouse/check" 1 fun input => do
    require exists summary(input.orderId) else .missing
    return .found

private def moved := relation fun move : reassignments.fields => {
  select { orderId := move.orderId }
}
private def owner := computation "warehouse/owner" 1 moved
private def review := flow "warehouse/check-order" 1
  from (owner.scan reassignments) to inspectOrder
  requires { delivery := .atLeastOnce, settlement := .admissionOnce }

private def service : Application :=
  { Remainder.service with
    queries := [byOrder], workflows := [inspectOrder]
    apis := [{ endpoints := [.get "order" "/orders/{id}" summary] }] }

private def localStore := realize service
  { Benchmark.localInfra with
    entities := .keyedTransactions
    imports := []
    processes := .postgres Benchmark.database
    admission := { capacity := 10 }
    readTables? := some [readTable Line "picking_line" [path% id]] }
  (flows := [bindFlow review (.postgres Benchmark.database) { batchSize := 1 }])

private def inherited : Deployment :=
  { localStore with infrastructure.outboxes? := some [warehouseFeed] }

#eval localStore.exportVerified
#eval inherited.exportVerified
end FlowChanges
