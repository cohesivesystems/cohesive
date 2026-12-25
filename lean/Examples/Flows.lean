import Cohesive.Channel
import Examples.Reassignment

/-! Two logical directions over one stream. No HTTP endpoint or running
database is needed to link them. All channel profiles here are illustrative. -/
namespace Picking
open Cohesive Cohesive.Portable

/-- The archive progresses independently of the review reader. -/
def archive := reviews.subscribe "warehouse/archive" 1

/-- One day of ordered history, in milliseconds. -/
def archiveWindow := 24 * 60 * 60 * 1000

/-- Independent delivery and recovery requirements over the same occurrences. -/
def warehouseFlows := flows {
  "warehouse/review-moves" 1 from (.changes reassignments.target) to (.subscription reviews.target) {
    delivery := .atLeastOnce
    recovery := .untilSettled
  }
  "warehouse/archive-moves" 1 from (.changes reassignments.target) to (.subscription archive.target) {
    delivery := .atLeastOnce
    ordering := .named "warehouse/line"
    recovery := .replay archiveWindow
  }
}

/-- Both subscriptions are private to this example. The linked query catalog
supplies the Line schema. No placement decisions participate in linking. -/
def warehouseGraph : Except String InteractionGraph := do
  let program ← (extend Remainder.deployment).application.lower
  InteractionGraph.derive program [reviews, archive]

/-- A queue has no history of already acknowledged messages. -/
def pendingQueue : Channel.Variant := {
  target := ⟨"pending", 1⟩
  evidence := ⟨"example/queue-assumptions", 1⟩
  facilities := [.reliableRetry, .durablePending, .occurrenceIdentity, .independentFlows]
}

/-- A recoverable consumer per subscription over a retained source. -/
def retainedLog : Channel.Variant := {
  target := ⟨"retained", 1⟩
  evidence := ⟨"example/log-assumptions", 1⟩
  facilities := [.reliableRetry, .durablePending, .occurrenceIdentity, .independentFlows]
  ordering := .named "warehouse/line"
  historyMs := some archiveWindow
}

/-- A candidate channel with two configurations. -/
def warehouseChannel : Channel := {
  target := ⟨"warehouse/moves", 1⟩
  variants := [pendingQueue, retainedLog]
}

/-- Inspect checked directions and every alternative without deploying a channel. -/
def inspectFlows : IO Unit := do
  let graph ← IO.ofExcept warehouseGraph
  let linked ← IO.ofExcept ((graph.linkFlows warehouseFlows).mapError (Lean.toJson · |>.compress))
  let report ← IO.ofExcept ((warehouseChannel.assess linked).mapError (Lean.toJson · |>.compress))
  IO.println (Lean.Json.mkObj [("flows", Lean.toJson linked), ("report", Lean.toJson report),
    ("selected", Lean.toJson (report.selected?.map (·.target)))]).pretty

end Picking
