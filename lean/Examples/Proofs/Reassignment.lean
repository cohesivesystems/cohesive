import Examples.Reassignment

/-! Check independent composition and admission before installing capture. -/
namespace Picking
open Cohesive Cohesive.Infra Cohesive.Storage

private def history := History.extend (extend Remainder.deployment)
private def tested := reassignment (cutover history)
private def accepts (stores : List StreamStore) : Bool :=
  let d := { tested with infrastructure := { tested.infrastructure with
    streamStores? := some stores } }
  d.assurance.toOption.isSome

#guard tested.assurance.toOption.isSome
#guard !accepts []
#guard !accepts [⟨reviews, none⟩, ⟨reviews, none⟩]
#guard !accepts [⟨reviews, some "/warehouse-consumers/search"⟩]
#guard !accepts [⟨{ reviews with maintenance := .transactional }, none⟩]
#guard !accepts [⟨{ reviews with stream := events Benchmark.StockReserved }, none⟩]

-- A second application can retain a different fact without publishing pages.
private def relocations := changes "warehouse/relocations" 1 Assignment fun old new => {
  where old.location != new.location
  select { site := new.location, former := old.location }
}
private def standalone (stream : Storage.Stream) : Deployment :=
  { history with infrastructure := { history.infrastructure with
      streamStores? := some [{ view := ⟨stream, .asynchronous .eventual, none⟩ }] } }

#guard (standalone relocations).assurance.toOption.isSome
private def invalidUpdate (f : UpdateProjection → UpdateProjection) : Bool :=
  match relocations with
  | .updates s => (standalone (.updates (f s))).assurance.toOption.isNone
  | _ => false
#guard invalidUpdate fun s => { s with changed := "priority" }
#guard invalidUpdate fun s => { s with changed := "partition" }
#guard invalidUpdate fun s => { s with columns := [⟨"id", .before, "location"⟩] }
#guard invalidUpdate fun s => { s with subject.revision := 99 }
#guard (standalone (events Benchmark.StockReserved)).assurance.toOption.isSome
#guard (standalone (events Benchmark.StockDepleted from Benchmark.takeStock)).assurance.toOption.isSome
#guard (standalone (events { Benchmark.StockReserved with fields := .nil })).assurance.toOption.isNone
#guard (standalone (.published Benchmark.StockReserved (some ⟨Benchmark.takeStock.id, 99⟩))).assurance.toOption.isNone
private def observe (a b : List (String × String)) :=
  match relocations with
  | .updates s => s.observe a b
  | _ => .error "expected update"
private def row (site : String) := [("location", site)]
#guard (observe (row "A") (row "B")).toOption ==
  some (some [("site", "B"), ("former", "A")])
#guard (observe (row "A") (row "A")).toOption == some none
#guard (observe [] (row "A")).toOption.isNone
end Picking

namespace Picking
open Cohesive Cohesive.Infra Cohesive.Storage

private def inherited := inheritedReviews (inheritedIndex (cutover history))
private def archive := reviews.subscribe "warehouse/archive" 1
private def acceptsFeeds (feeds : List (SourceBinding Outbox)) : Bool :=
  let d := { inherited with infrastructure := { inherited.infrastructure with
    outboxes? := some feeds
    streamStores? := some [{ view := reviews }, { view := archive }] } }
  d.assurance.toOption.isSome

#guard (inheritedIndex (cutover history)).assurance.toOption.isSome
#guard inherited.assurance.toOption.isSome
#guard (inheritedReviews history).assurance.toOption.isSome
#guard acceptsFeeds [warehouseFeed]
#guard !acceptsFeeds [{ warehouseFeed with config.table := "pick_dirty" }]

private def acceptsInboxes (xs : List (SourceBinding PageInbox)) : Bool :=
  let d := { tested with infrastructure := { tested.infrastructure with
    incrementalPages? := some { inboxes? := some xs } } }
  d.assurance.toOption.isSome

#guard acceptsInboxes [indexSubscriber Line]
#guard !acceptsInboxes []
#guard !acceptsInboxes [indexSubscriber Line, indexSubscriber Line]
#guard !acceptsInboxes [{ indexSubscriber Line with subject.revision := 99 }]
#guard !acceptsInboxes [{ indexSubscriber Line with config.poll := "" }]
#guard !acceptsInboxes [{ indexSubscriber Line with config.table := "picking_line" }]
private def withFeed (d : Deployment) :=
  { d with infrastructure := { d.infrastructure with outboxes? := some [warehouseFeed] } }
#guard (withFeed (standalone reassignments)).assurance.toOption.isSome
#guard (withFeed (inheritedIndex (cutover history))).assurance.toOption.isNone
#guard !acceptsFeeds []
#guard !acceptsFeeds [warehouseFeed, warehouseFeed]
#guard !acceptsFeeds [{ warehouseFeed with subject.revision := 99 }]
#guard !acceptsFeeds [{ warehouseFeed with config.before := warehouseFeed.config.after }]
#guard !acceptsFeeds [{ warehouseFeed with config.table := "picking_line" }]
#guard !accepts [⟨reviews, none⟩, ⟨reviews.subscribe "warehouse/archive" 0, none⟩]
#guard !accepts [⟨reviews, none⟩, ⟨archive, none⟩, ⟨archive, none⟩]
end Picking
