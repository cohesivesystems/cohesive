import Examples.Flows

/-! The same logical directions can be checked against different supplies.
These are local claims over fixtures, without a live channel or host. -/
namespace FlowChecks
open Cohesive Cohesive.Portable Cohesive.Portable.InteractionGraph Picking

private def linked := warehouseGraph.toOption.bind fun g => (g.linkFlows warehouseFlows).toOption

private def check (variants : List Channel.Variant) := linked.bind fun fs =>
  ({ warehouseChannel with variants }.assess fs).toOption

private def refused (v : Channel.Variant) (gap : Channel.Gap) : Bool :=
  (check [v]).any fun r => r.selected?.isNone &&
    r.alternatives.any fun a => a.rejections.any (·.reason == gap)

-- The queue alone meets the first demand. Sharing it with the archive also
-- requires ordered replay. Reordering the alternatives has no effect.
#guard linked.any fun fs =>
  fs.size == 2 && fs[0]?.any fun review =>
  fs[1]?.any fun history =>
    review.declaration.location != history.declaration.location &&
    review.source == history.source && review.declaration.destination != history.declaration.destination &&
    (warehouseChannel.assess #[review]).toOption.any (·.selected? == some pendingQueue) &&
    (warehouseChannel.assess fs).toOption.any (·.selected? == some retainedLog)
#guard (check [retainedLog, pendingQueue]) == check [pendingQueue, retainedLog]
#guard refused pendingQueue (.history archiveWindow none)
#guard refused { retainedLog with historyMs := some (archiveWindow - 1) }
  (.history archiveWindow (some (archiveWindow - 1)))
#guard refused { retainedLog with ordering := .named "warehouse/order" }
  (.order (.named "warehouse/line") (.named "warehouse/order"))

-- Meeting each subscriber's demand in a different configuration is insufficient.
private def historyOnly := { retainedLog with
  facilities := retainedLog.facilities.erase .durablePending }
#guard (check [historyOnly, pendingQueue]).any fun r =>
  r.selected?.isNone && r.alternatives.size == 2 &&
  r.alternatives.all (fun a => !a.rejections.isEmpty)
#guard refused { retainedLog with facilities := retainedLog.facilities.erase .independentFlows }
  (.missing .independentFlows)
#guard refused { retainedLog with facilities := retainedLog.facilities.erase .occurrenceIdentity }
  (.missing .occurrenceIdentity)
#guard (check [retainedLog, retainedLog]).isNone
#guard (check [{ retainedLog with ordering := .unordered }]).isNone
#guard (check [{ retainedLog with evidence := ⟨"unknown", 0⟩ }]).isNone
#guard (warehouseChannel.assess #[]).toOption.isNone

private def failure (ds : List Flow.Declaration) : Option Flow.Problem :=
  warehouseGraph.toOption.bind fun g =>
    match g.linkFlows ds with
    | .ok _ => none
    | .error d => some d.problem

private def review := warehouseFlows.head (by decide)
#guard failure [review, review] == some .duplicateIdentity
#guard failure [review, { review with target := ⟨"other", 2⟩ }] == some .duplicateRoute
#guard failure [{ review with target := ⟨"bad", 0⟩ }] == some .invalidIdentity
#guard failure [{ review with requires.recovery := .replay 1000 }] == some .invalidReplay
#guard failure [{ review with requires.recovery := .untilSettledAndReplay 1000 }] == some .invalidReplay
#guard failure [{ review with requires :=
  { review.requires with ordering := .named "input", recovery := .untilSettledAndReplay 0 } }] == some .invalidReplay
#guard failure [{ review with requires.ordering := .named "" }] == some .emptyDomain
#guard failure [{ review with origin := review.destination, destination := review.origin }] ==
  some .disconnected
private def stale := Node.subscription ⟨archive.target.id, 2⟩
#guard failure [{ review with destination := stale }] == some (.missing stale)

-- Combining separately linked batches cannot bypass the same route check.
#guard warehouseGraph.toOption.any fun g =>
  (g.linkFlows [review]).toOption.any fun one =>
  (g.linkFlows [{ review with target := ⟨"alternate", 1⟩ }]).toOption.any fun two =>
    match warehouseChannel.assess (one ++ two) with
    | .error (.duplicateRoute _) => true
    | _ => false

-- Both images have the same shape. Resolve the role explicitly, never by
-- choosing the first port or inspecting the before/after field names.
private def line := Node.definition .entity ⟨Line.id, Line.revision⟩
private def images := flows {
  "warehouse/before" 1 from line to (.changes reassignments.target) via (.image line .before)
    { delivery := .atLeastOnce }
  "warehouse/after" 1 from line to (.changes reassignments.target) via (.image line .after)
    { delivery := .atLeastOnce }
}
#guard failure images == none
#guard failure (images.map fun d => { d with connection := .direct none }) == some .ambiguous

-- Streaming facts and direct workflow calls are both first-class directions.
-- A protocol guarantee can cover either constituent demand, never a commit.
open Benchmark in
private def calls := flows {
  "test/reserve" 1 from (.workflow fulfill) to (.transition takeStock)
    { delivery := .atMostOnce }
  "test/reply" 1 from (.transition takeStock) to (.workflow fulfill)
    { delivery := .protocolExactlyOnce }
}

#guard Benchmark.service.interactions.toOption.any fun g =>
  (g.linkFlows calls).toOption.any fun fs =>
    let reserve := Node.transition Benchmark.takeStock
    let full := { retainedLog with facilities := .duplicateSuppression :: retainedLog.facilities }
    let assess := fun v => ({ warehouseChannel with variants := [v] }.assess fs).toOption
    fs.map (·.source.boundary) == #[.argument reserve, .result reserve] &&
    (assess retainedLog).any (·.selected?.isNone) &&
    (assess full).any (·.selected?.isSome) &&
    (assess { full with facilities := full.facilities.erase .reliableRetry }).any (·.selected?.isNone)

-- Publication and subscription identities remain exact. Changing which
-- producer a subscriber accepts invalidates the same named direction.
open Benchmark Cohesive.Storage in
private def publication (publisher : Option IR.Ref) :=
  let view : StreamView := ⟨.published StockReserved publisher, .asynchronous .eventual, none⟩
  let ds := flows {
    "test/events" 1 from (.transition takeStock) to (.subscription view.target)
      { delivery := .atLeastOnce }
  }
  service.lower.toOption.bind fun app =>
    (InteractionGraph.derive app [view]).toOption.bind fun g => (g.linkFlows ds).toOption

#guard (publication (some ⟨Benchmark.takeStock.id, Benchmark.takeStock.revision⟩)).any fun fs =>
  fs.size == 1 && fs[0]?.any (·.source.boundary == .occurrence (.event Benchmark.StockReserved))
#guard (publication none).isSome
#guard (publication (some ⟨Benchmark.takeStock.id, 1⟩)).isNone

-- Synthetic ports exercise the same check as derived applications.
private def emitter : Computation := {
  node := .operator ⟨"test/out", 1⟩
  outputs := #[{ boundary := .value, payload := some integer }]
}

private def connect (kind : Option Contract) : Option Flow.Problem :=
  let sink : Computation := { node := .operator ⟨"test/in", 1⟩
                              inputs := #[{ boundary := .value, payload := kind }] }
  let ds := flows {
    "test/value" 1 from emitter.node to sink.node { delivery := .atLeastOnce }
  }
  match Flow.link ⟨"test", 1⟩ #[emitter, sink] ds with
  | .ok _ => none
  | .error d => some d.problem

#guard connect (some integer) == none
#guard connect none == some (.incompatible .unresolved)
#guard connect (some text) == some (.incompatible .payload)

end FlowChecks
