import Examples.Receivers

/-! The source, intermediate result, and destination have three different
shapes. The same transformation also runs against a snapshot. -/
namespace CompositionChecks
open Cohesive Cohesive.Portable Cohesive.Portable.InteractionGraph Restock Benchmark
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax

private def bulkItems := relation fun sample : classifyDemand.result => {
  where sample.bulk == true
  select { item := sample.sku }
}

private def bulk := classifyDemand.compose bulkItems

private def review := flow "restock/bulk" 1 from reservationEvents through bulk to replenish
  requires { delivery := .atLeastOnce, settlement := .admissionOnce }

private def rows : List (Record StockReserved.fields) :=
  [("A", 3, ()), ("NONSTOCK", 10, ()), ("B", 10, ()), ("B", 10, ())]
#guard (bulk.over .scan).eval rows == [("B", ()), ("B", ())]
private def inlineBulk := relation {
  from sample in classifyDemand where sample.bulk == true select { item := sample.sku }
}
#guard (inlineBulk.over .scan).eval rows == (bulk.over .scan).eval rows
private def observed : List (String × Unit) := (reservationEvents.through bulk).query.eval rows
#guard observed == (bulkItems.over demandSamples.query).eval rows

-- The same names and ports can participate in different compositions.
-- Both chains below use the same publisher, workflow and payload shape.
private def allItems := relation fun s : StockReserved.fields => { select { item := s.sku } }
private def every := flow "restock/every" 1 from reservationEvents through allItems to replenish
  requires { delivery := .atLeastOnce }

#guard (app.linkFlows [review, every]).toOption.any fun p =>
  p.flows[0]?.any fun a => p.flows[1]?.any fun b =>
    a.source == b.source && a.sink == b.sink && a.declaration.target != b.declaration.target &&
    a.sink.boundary == .argument (.workflow replenish) &&
    ((Infra.retainedChannel deployment.infrastructure.processes).assess p.flows).toOption.any
      (·.selected?.isSome)

-- The command input retains its refinement, the event producer its exact
-- identity. Only the intermediate mapping sees the projected key.
#guard plan.toOption.any fun p => p.flows[0]?.any fun f =>
  let source : Source := f.source
  let sink : Sink := f.sink
  f.declaration.origin == .transition takeStock &&
  f.declaration.destination == .transition recordDemand &&
  source.boundary == .occurrence (.event StockReserved) &&
  source.producer == some (.transition takeStock) &&
  source.payload == some (.object StockReserved.fields) &&
  sink.boundary == .argument (.transition recordDemand) &&
  sink.payload == some (.object Sample.shape) && !sink.constraints.isEmpty

-- The short and expanded spellings emit identical executable bindings.
private def inlineSamples := relation {
  from fact in reservationEvents
  where (fact.sku == "NONSTOCK") == false
  select { sku := fact.sku, units := fact.quantity, bulk := 10 <= fact.quantity }
}
private def previous := flow "restock/samples" 1 from inlineSamples as sample
  to recordDemand(sample.sku) { units := sample.units, bulk := sample.bulk }
  requires { delivery := .atLeastOnce, settlement := .commandOnce }
private def expanded := flow "restock/samples" 1
  from reservationEvents through classifyDemand as sample
  to recordDemand(sample.sku) { units := sample.units, bulk := sample.bulk }
  requires { delivery := .atLeastOnce, settlement := .commandOnce }
private def replaceFirst (d : Infra.Deployment) (replacement : RelationalFlow) : Infra.Deployment :=
  { d with flows := d.flows.map fun b =>
    if b.flow.target == samples.target then { b with flow := replacement } else b }
#guard (replaceFirst deployment expanded).flowPlans.toOption.any fun current =>
  (replaceFirst deployment previous).flowPlans.toOption.any fun other => Lean.toJson current == Lean.toJson other

-- Explicit naming replaces the anonymous operator identity. The independently
-- executable definition is exactly the one used by the deployed flow.
#guard deployment.flowPlans.toOption.any fun current =>
  current.head?.any fun f => classifier.lower.toOption.any fun c =>
    Lean.toJson f.computation == Lean.toJson c && f.computation.target != f.target
#guard rows.all fun row => classifier.eval row == inlineSamples.transform.apply row

-- Two consumers can share one exact operator, but the same operator name
-- cannot acquire a second body or revision inside a deployment.
private def sibling := flow "restock/sibling" 1 from demandSamples as sample
  to recordDemand(sample.sku) { units := sample.units, bulk := sample.bulk }
  requires { delivery := .atLeastOnce, settlement := .commandOnce }
#guard (app.linkFlows [samples, sibling]).toOption.any fun p =>
  (p.graph.computations.filter (·.node == classifier.ports.node)).size == 1
private def conflict := computation "restock/classify" 1 allItems
private def conflicting := flow "restock/conflict" 1
  from (conflict.events StockReserved takeStock) to replenish
  requires { delivery := .atLeastOnce }
#guard (app.linkFlows [samples, conflicting]).toOption.isNone

-- Mutate an inspection catalog to exercise each boundary independently.
private def rejects (edit : Computation → Computation) (problem : Flow.Problem) : Bool :=
  plan.toOption.any fun p =>
    let nodes := p.graph.computations.map fun c =>
      if c.node == .transform samples.target then edit c else c
    match Flow.link p.graph.application nodes [samples.direction] with
    | .ok _ => false
    | .error err => err.problem == problem

#guard rejects (fun c => { c with inputs := c.inputs.map fun port =>
  { port with producer := some (.transition putBack) } }) (.incompatible .producer)
#guard rejects (fun c => { c with outputs := c.outputs.map fun port =>
  { port with constraints := [] } }) (.incompatible .constraints)
#guard rejects (fun c => { c with outputs := #[] }) .disconnected
#guard rejects (fun c => { c with outputs := c.outputs ++ c.outputs }) .ambiguous

-- Stage inputs and projected column visibility are checked at elaboration.
example : True := by
  fail_if_success have _ := classifyDemand.compose classifyDemand
  fail_if_success have _ := reservationEvents.through bulkItems
  fail_if_success
    have _ := flow "bad/hidden" 1 from reservationEvents through classifyDemand as sample
      to recordDemand(sample.sku) { units := sample.quantity, bulk := sample.bulk }
      requires { delivery := .atLeastOnce }
  trivial

end CompositionChecks
