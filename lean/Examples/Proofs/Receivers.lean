import Examples.Receivers

/-! Exercise the real transition, receiver mappings and workflow interpreter.
The fixture supplies the trusted commit and one-row repository boundaries. -/
namespace ReceiverChecks
open Cohesive Cohesive.Temporal Cohesive.Portable Cohesive.Portable.Receiver Restock Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.RelationSyntax

private def scope : IR.Ref := ⟨app.id, app.revision⟩

-- Assign one stable identity to each emission of a single simulated commit.
private def publications (qty : Int) : List Occurrence :=
  let before : Record InventoryItem.schema.shape :=
    row{ sku := "SKU", partition := "local", available := 10 }
  match takeStock.action.decide before (row{ quantity := qty }) with
  | .error _ => []
  | .ok result => result.emissions.zipIdx.map fun (fact, i) =>
    Occurrence.committed scope app.partition s!"commit-1/{i}" ⟨10, 12⟩ takeStock fact

private abbrev State := Record Demand.schema.shape
local instance : BEq State := ⟨IR.sameRecord Demand.schema.shape⟩
private def initialDemand (requested : Bool) : State :=
  row{ sku := "SKU", partition := "local", lastUnits := 0, bulk := false, requested := requested }

-- The same interpreter executes the direct command and the workflow's command.
private def step : Workflow.Step → StateT State (Except String) Bool
  | .existsRow .. => throw "unexpected read"
  | .call (s := s) (root := root) op key args => do
    unless root.id == Demand.id && key.partition == "local" && key.id == "SKU" do
      throw "wrong owner, partition or local key"
    if h : s.shape = Demand.schema.shape then
      let before ← get
      match op.action.decide (h.symm ▸ before) args with
      | .error _ => return false
      | .ok applied =>
        let after := cast (congrArg Record h) applied.after
        unless planning.invariant.eval after () do throw "invalid candidate"
        set after
        return true
    else throw "wrong state type"

private def simulate (qty : Int) (pending : Bool) : Except String (Array Outcome × State) := do
  let checked ← plan
  let mut state := initialDemand pending
  let mut outcomes := #[]
  for fact in publications qty do
    let (results, after) ← (checked.dispatch fact (fun _ => step)).run state
    state := after
    for result in results do
      let .finished _ outcome := result | throw (Lean.toJson result).compress
      outcomes := outcomes.push outcome
  return (outcomes, state)

#guard (simulate 0 false).toOption == some (#[], initialDemand false)
#guard (simulate 3 false).toOption == some (#[.command true], ("SKU", "local", 3, false, false, ()))
#guard (simulate 10 false).toOption == some
  (#[.command true, .workflow "applied" false], ("SKU", "local", 10, true, true, ()))
#guard (simulate 10 true).toOption == some
  (#[.command false, .workflow "pending" false], initialDemand true)

-- These directions participate in the existing graph and channel matcher.
#guard plan.toOption.any fun p =>
  let channel : Channel := {
    target := ⟨"test/receiver", 1⟩
    variants := [{ target := ⟨"retained", 1⟩, evidence := ⟨"test/assumption", 1⟩
                   facilities := [.reliableRetry, .durablePending, .occurrenceIdentity, .independentFlows] }] }
  let consumer := InteractionGraph.Node.receiver samples.direction.target
  p.flows.size == 2 && (channel.assess p.flows).toOption.any (·.selected?.isNone) &&
  ((Cohesive.Infra.retainedChannel deployment.infrastructure.processes).assess p.flows).toOption.any (·.selected?.isSome) &&
  (p.graph.incoming consumer).any (·.origin == .event StockReserved) &&
  (p.graph.outgoing consumer).any (·.destination == .transition recordDemand)

private def sample (quantity : Int) (key := "SKU") (revision := takeStock.revision) : Occurrence :=
  ⟨scope, app.partition, "event-1", ⟨10, 12⟩,
    .published StockReserved (some ⟨takeStock.id, revision⟩), (key, quantity, ())⟩

private def rejected (fact : Occurrence) (problem : Problem) : Bool :=
  plan.toOption.any fun p => p.routes[0]?.any fun r =>
    match r.prepare fact with
    | .error why => why == problem
    | _ => false

#guard rejected (sample 0) (.invalidInput [Units.code])
#guard rejected (sample 1 "a/b") .invalidKey
#guard rejected { sample 1 with partition := "other" } (.source .foreignScope)
#guard rejected { sample 1 with occurrence := "" } (.source .missingOccurrence)
#guard rejected (sample 1 "SKU" 1) (.source .contract)
#guard rejected ⟨scope, app.partition, "event-1", ⟨10, 12⟩,
  .published { id := StockReserved.id, revision := 2, fields := StockReserved.fields }
    (some ⟨takeStock.id, takeStock.revision⟩), ("SKU", 1, ())⟩ (.source .contract)

-- A subscriber dropping quantity still has to compare the original event.
private def reviews := relation { from fact in reservationEvents select { item := fact.sku } }
private def review := flow "test/review" 1 from reviews to replenish
  requires { delivery := .atLeastOnce, recovery := .untilSettled }

private def accept (r : Route) (p : Occurrence) := (r.prepare p).toOption.join
#guard (app.linkReceivers [samples, review]).toOption.any fun p =>
  p.routes[0]?.any fun a => p.routes[1]?.any fun b =>
  (accept a (sample 1)).any fun first => (accept b (sample 1)).any fun second =>
  first.key != second.key &&
  (accept b (sample 1)).any (second.sameReplay ·) &&
  (accept b (sample 2)).any (fun altered => altered.key == second.key && !second.sameReplay altered) &&
  (accept b { sample 1 with occurrence := "event-2" }).any (·.key != second.key)

-- Invalid input and interruption are separate observations. The second
-- subscriber still receives its own independently identified invocation.
private def dispatch (qty : Int) : Except String (Array Observation) := do
  let p ← app.linkReceivers [samples, review]
  p.dispatch (sample qty) fun key _ =>
    if key.flow == samples.direction.target then throw "lost acknowledgement" else pure true

#guard (dispatch 0).toOption.any fun results => match results.toList with
  | [.invalid _ (.invalidInput _), .finished _ (.workflow "applied" false)] => true
  | _ => false
#guard (dispatch 1).toOption.any fun results => match results.toList with
  | [.interrupted a "lost acknowledgement", .finished b (.workflow "applied" false)] =>
    a.origin == b.origin && a.flow != b.flow
  | _ => false

-- Preserve exact semantics even when a caller reuses an ID and revision.
private def stale := { replenish with revision := 2 }
private def other := { replenish with durability := .required }
private def startWith (w : Workflow Item Decision) :=
  flow "test/start" 1 from depletionRequests to w
    requires { delivery := .atLeastOnce }

#guard (app.linkReceivers [startWith stale]).toOption.isNone
#guard (app.linkReceivers [startWith other]).toOption.isNone
#guard (app.linkReceivers [samples, samples]).toOption.isNone
#guard (service.linkReceivers [samples]).toOption.isNone

-- Declaring a vocabulary cannot stand in for a publication site.
private def silent : Transition InventoryItem Adjustment ReserveResult [StockReserved, StockDepleted] :=
  { takeStock with action := ⟨[], .ret (.lit (ReserveResult.member "reserved"))⟩ }
private def silentRequests := relation {
  from fact in (StreamRelation.events StockDepleted silent) select { item := fact.sku }
}
private def missingSite := flow "test/silent" 1 from silentRequests to replenish
  requires { delivery := .atLeastOnce }
private def silentApp : Application :=
  { app with entities := [planning, entityModule InventoryItem {
               invariant := stock.invariant
               transitions := [silent, putBack]
               queries := [stockSummary] }],
             workflows := [replenish], queries := [],
             apis := [{ endpoints := [.jsonLines "stock" stockSummary] }] }
#guard silentApp.checkLinks.isOk
#guard (silentApp.linkReceivers [missingSite]).toOption.isNone
#guard (app.linkReceivers [missingSite]).toOption.isNone

-- Projection arithmetic remains subject to the existing admission rules.
private def arithmetic := flow "test/double" 1 from reservationEvents as fact
  to recordDemand(fact.sku) { units := fact.quantity + fact.quantity, bulk := false }
  requires { delivery := .atLeastOnce }

#guard (app.linkReceivers [arithmetic]).toOption.isNone

-- Invalid command keys and wrong binders fail while elaborating the DSL.
example : True := by
  fail_if_success
    have _ := flow "test/wrong-key" 1 from reservationEvents as fact
      to recordDemand(fact.quantity) { units := fact.quantity, bulk := false }
      requires { delivery := .atLeastOnce }
  fail_if_success
    have _ := flow "test/wrong-binder" 1 from reservationEvents as fact
      to recordDemand(other.sku) { units := fact.quantity, bulk := false }
      requires { delivery := .atLeastOnce }
  trivial

end ReceiverChecks
