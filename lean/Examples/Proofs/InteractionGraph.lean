import Examples.Reassignment
import Examples.Shared.Saga
import Examples.Shared.Packing
import Examples.Shared.Shipping
import Examples.Shared.Freight

/-! Graph conformance over existing models. Assert on typed edges, independently
of inspection JSON, physical placement and runtime scheduling. -/
namespace GraphChecks
open Cohesive Cohesive.Portable Cohesive.Infra Cohesive.Storage
open InteractionGraph

private def reserve := Node.transition Benchmark.takeStock
private def order := Node.definition .entity ⟨"example/order", 4⟩
private def stock := Node.definition .entity ⟨"example/inventory", 4⟩

-- HTTP and JSON Lines bind the same workflow. The graph sees one invocation
-- site and two real publication sites, including a conditional depletion.
#guard Benchmark.service.interactions.toOption.any fun g =>
  let submit := Node.definition .workflow ⟨"fulfillment/submit", 2⟩
  let facts := g.outgoing reserve
  g.application == ⟨"fulfillment/service", 17⟩ &&
  (g.outgoing stock).any (fun e => e.use == .owns && e.destination == reserve) &&
  ((g.outgoing submit).filter (·.destination == reserve)).size == 1 &&
  (g.incoming (.definition .transition ⟨"fulfillment/reserve", 1⟩)).isEmpty &&
  facts.map (·.destination) == #[.definition .event ⟨"fulfillment/stock-reserved", 1⟩,
    .definition .event ⟨"fulfillment/stock-depleted", 1⟩] &&
  facts.all (·.source.isSome) && facts[1]?.any (·.path.contains .yes) &&
  -- The shared catalog contains unused slots. Only actual scans are dependencies.
  (g.outgoing (.definition .query ⟨"fulfillment/submitted", 1⟩)).map (·.destination) == #[order] &&
  (g.outgoing (.definition .query ⟨"fulfillment/details", 1⟩)).any (fun e =>
    e.destination == stock && e.path.contains (.subquery "reservations") && e.path.contains .right)

#guard Benchmark.sagaService.interactions.toOption.any fun g =>
  (g.outgoing (.definition .workflow ⟨"fulfillment/submit", 6⟩)).any fun e =>
    e.destination == .definition .transition ⟨"fulfillment/release", 1⟩ && e.path.contains .undo

-- Linking rejects a stale child. Inspecting a private child never requires
-- exposing it as an endpoint.
open Fulfillment in
private def packing (child : Workflow ReservationInput ReservationResult) : Application :=
  { id := "test/packing", revision := 1, partition := "west", repository := .durableAtomicEntity
    entities := [picks], queries := [reservations], workflows := [packByChild, child]
    apis := [{ endpoints := [.jsonLines "pack" packByChild] }] }

#guard (packing Fulfillment.packReservation).interactions.toOption.any fun g =>
  let parent := Node.definition .workflow ⟨"fulfillment/pack-by-child", 1⟩
  let child := Node.definition .workflow ⟨"fulfillment/pack-reservation", 1⟩
  (g.outgoing parent).any (fun e => e.destination == child && e.path.contains .body) &&
  (g.outgoing child).any (·.destination == .definition .transition ⟨"fulfillment/pack-line", 1⟩)
#guard (packing { Fulfillment.packReservation with revision := 2 }).interactions.toOption.isNone

private def scheduled : Application :=
  { Benchmark.service with workflows := [Shipping.durable]
                           apis := [{ endpoints := [.jsonLines "order" orderSummary] }] }

#guard scheduled.interactions.toOption.any fun g =>
  let ship := Node.definition .workflow ⟨"shipping/ship", 1⟩
  let request := Node.request Shipping.shipment.contract
  (g.outgoing ship).any (·.destination == request) &&
  (g.outgoing request).all (·.destination == ship) &&
  ((g.outgoing request).filter (·.use matches .outcome _)).size == 2 &&
  (g.outgoing ship).any (fun e => e.destination == .definition .event Shipping.started &&
    e.path.any (· matches .continuation _)) &&
  (g.incoming ship).any (·.origin == .incoming Shipping.delivered) &&
  (g.outgoing ship).any (·.use == .cleanup Shipping.cleanup)

open Freight in
private def freight (op : Transition Load Insert Outcome
    (publishes := [StopInserted]) (requests := [CalculateDistance])) :=
  op.interactions "west" invariant seed

private def distance := Node.request ⟨"routing/calculate-distance", 1⟩
private def inserted := Node.definition .event ⟨"freight/stop-inserted", 1⟩

#guard (freight Freight.insertStop).toOption.any fun g =>
  (g.incoming distance).map (·.use) == #[.dispatch .deferred] &&
  (g.outgoing distance).map (·.destination) == #[.definition .transition ⟨"freight/apply", 1⟩,
    .definition .transition ⟨"freight/failed", 1⟩] &&
  (g.incoming inserted).map (·.origin) == #[.definition .transition ⟨"freight/insert", 1⟩]

-- The inline entry declares the same event vocabulary. Only its success
-- handler actually emits the event. Do not invent a second producer.
#guard (freight Freight.insertMeasured).toOption.any fun g =>
  (g.incoming distance).map (·.use) == #[.dispatch .inlineReply] &&
  (g.outgoing distance).map (·.use) == #[.success, .failure] &&
  (g.incoming inserted).map (·.origin) == #[.definition .transition ⟨"freight/insert-measured/reply", 1⟩]

open Picking in
private def warehouse := inheritedReviews (inheritedIndex (cutover (History.extend (extend Remainder.deployment))))
private def archive := Picking.reviews.subscribe "warehouse/archive" 1
private def privateArchive : Deployment :=
  { warehouse with infrastructure := { warehouse.infrastructure with
      streamStores? := some [{ view := Picking.reviews }, { view := archive }] } }

-- Public aliases share one subscription. A private archive adds an independent
-- consumer, without duplicating the underlying change projection.
#guard warehouse.interactions.toOption.any fun g =>
  warehouse.application.interactions.toOption == some g &&
  (g.outgoing (.changes Picking.reassignments.target)).size == 1
#guard privateArchive.interactions.toOption.any fun g =>
  let update := Node.changes Picking.reassignments.target
  (g.incoming update).size == 1 &&
  (g.outgoing update).map (·.destination) ==
    #[.subscription Picking.reviews.target, .subscription archive.target]

-- Deployment and application inspection share the exact producer check.
private def depletion : StreamView :=
  ⟨events Benchmark.StockDepleted from Benchmark.takeStock, .asynchronous .eventual, none⟩

private def exposed (a b : StreamView) : Application :=
  { Benchmark.service with apis := [{ endpoints := [.get "events" "/events" a,
    .get "second" "/second" b] }] }

#guard (exposed depletion depletion).interactions.toOption.any fun g =>
  (g.outgoing (.event Benchmark.StockDepleted)).map (·.use) ==
    #[.subscribes (some ⟨"fulfillment/reserve", 2⟩) (.asynchronous .eventual)]
#guard (exposed depletion { depletion with
  stream := .published Benchmark.StockDepleted (some ⟨"fulfillment/reserve", 1⟩) }).interactions.toOption.isNone
#guard (exposed depletion { depletion with maintenance := .transactional }).interactions.toOption.isNone

-- Changing protocol aliases alone cannot create an application interaction.
#guard Benchmark.service.interactions.toOption.any fun g =>
  let changed := { Benchmark.service with apis := [{ endpoints := [.jsonLines "other" Benchmark.fulfill] }] }
  changed.interactions.toOption == some g

-- A workflow's command and result directions must match the linked operation.
-- Keeping a record layout while dropping a field refinement changes the port.
private def mismatch (send : Port .output) (recv : Port .input) : Option Mismatch :=
  match send.connect recv with
  | .ok _ => none
  | .error reason => some reason

#guard Benchmark.service.interactions.toOption.any fun g =>
  (g.computation? (.workflow Benchmark.fulfill)).any fun w =>
  (g.computation? reserve).any fun op =>
  (w.outputs.find? (·.boundary == .argument reserve)).any fun send =>
  (op.inputs.find? (·.boundary == .argument reserve)).any fun recv =>
  (op.outputs.find? (·.boundary == .result reserve)).any fun result =>
  (w.inputs.find? (·.boundary == .result reserve)).any fun reply =>
    send.constraints == [⟨"quantity", Benchmark.Quantity⟩] &&
    mismatch send recv == none &&
    mismatch { send with constraints := [] } recv == some .constraints &&
    mismatch result reply == none &&
    mismatch result { reply with payload := some text } == some .payload &&
    (g.computation? stock).any (fun state =>
      state.outputs.any fun p => op.inputs.any fun q => mismatch p q == none)

-- Both reads project a single text field named id. Their cardinalities
-- and protocol roles still differ. The unused catalog entries add no inputs.
#guard Benchmark.service.interactions.toOption.any fun g =>
  let row := Shape.field "id" text .nil
  let point := Node.definition .read ⟨"fulfillment/by-id", 1⟩
  let query := Node.definition .query ⟨"fulfillment/matching", 1⟩
  (g.computation? point).any fun p =>
  (g.computation? query).any fun q =>
    q.inputs.size == 2 &&
    p.outputs.any (fun o => o.payload == some (.optional row)) &&
    q.outputs.any (fun o => o.payload == some (.collection row))

-- A declared update without a local row catalog exposes both obligations.
#guard (exposed Picking.reviews Picking.reviews).interactions.toOption.any fun g =>
  (g.computation? (.changes Picking.reassignments.target)).any fun projection =>
    projection.inputs.size == 2 && projection.inputs.all (·.payload.isNone)

-- The projection is shared, its consumers are independent. The external
-- Line table has a linked catalog schema even without a local entity module.
#guard privateArchive.interactions.toOption.any fun g =>
  let source := Node.definition .entity ⟨Picking.Line.id, Picking.Line.revision⟩
  (g.computation? (.changes Picking.reassignments.target)).any fun changes =>
  (g.computation? source).any fun line =>
  changes.inputs.map (·.boundary) == #[.image source .before, .image source .after] &&
  changes.inputs.all (fun i => i.payload == some (.object Picking.Line.schema.shape) &&
    line.outputs.any fun o => mismatch o i == none) &&
  changes.outputs.size == 1 &&
  [Picking.reviews, archive].all fun view =>
    (g.computation? (.subscription view.target)).any fun consumer =>
      changes.outputs.any fun o => consumer.inputs.any fun i => mismatch o i == none

#guard (exposed depletion depletion).interactions.toOption.any fun g =>
  let topic := Node.event Benchmark.StockDepleted
  (g.computation? topic).isNone &&
  (g.computation? reserve).any fun op =>
  (g.computation? (.subscription depletion.target)).any fun sub =>
  (op.outputs.find? (·.boundary == .occurrence topic)).any fun send =>
  sub.inputs.any fun recv =>
    send.payload == some (.object Benchmark.StockDepleted.fields) &&
    mismatch send recv == none &&
    mismatch { send with producer := none } recv == some .producer &&
    mismatch { send with producer := some (.definition .transition ⟨"fulfillment/reserve", 1⟩) }
      recv == some .producer &&
    mismatch send { recv with boundary := .occurrence (.definition .event
      ⟨Benchmark.StockDepleted.id, 2⟩) } == some .boundary

-- The reply contains meters. Capturing routeRevision belongs to the mapping
-- into the private command. It must not leak into the service contract.
#guard (freight Freight.insertStop).toOption.any fun g =>
  let r := Freight.CalculateDistance
  (g.computation? (.definition .transition ⟨"freight/insert", 1⟩)).any fun caller =>
  (g.computation? (.transition Freight.applyDistance)).any fun success =>
  (g.computation? (.transition Freight.distanceFailed)).any fun failure =>
    caller.outputs.any (fun p => p.boundary == .argument distance && p.payload == some (.object r.input)) &&
    success.inputs.any (fun p => p.boundary == .success distance && p.payload == some (.object r.output)) &&
    failure.inputs.any (fun p => p.boundary == .failure distance && p.payload == some (.object r.errors))

#guard scheduled.interactions.toOption.any fun g =>
  (g.computation? (.workflow Shipping.durable)).any fun ship =>
    ship.inputs.any fun p =>
      p.boundary == .message (.incoming Shipping.delivered) &&
      mismatch { boundary := p.boundary, payload := none } p == some .unresolved

-- A two-operator dataflow needs no entity, transport or caller-provided
-- conversion. Run real expressions on both sides of the checked handoff.
private abbrev Count := Shape.field "count" integer .nil
private def inc : Expr Count .nil (.object Count) :=
  .cons (.add (.left .here) (.lit 1)) (.lit ())
private def positive : Expr Count .nil flag := .le (.lit 1) (.left .here)
private def first := Computation.expression ⟨"test/increment", 1⟩ inc
private def second := Computation.expression ⟨"test/positive", 1⟩ positive

example (_send : Port .output) (_recv : Port .input) : True := by
  fail_if_success have _ := _recv.connect _send
  trivial

private def incrementThenCheck (x : Int) : Except Mismatch Bool := do
  let transfer ← first.outputs[0].connect second.inputs[0]
  return positive.eval (transfer (inc.eval (x, ()) ())) ()

example (x : Int) : incrementThenCheck x = .ok (positive.eval (inc.eval (x, ()) ()) ()) := by
  rfl

#guard (incrementThenCheck 0).toOption == some true
#guard (incrementThenCheck (-1)).toOption == some false

end GraphChecks
