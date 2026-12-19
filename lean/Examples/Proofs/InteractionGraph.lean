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

end GraphChecks
