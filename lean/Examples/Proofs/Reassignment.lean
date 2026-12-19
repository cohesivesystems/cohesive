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
      streamStores? := some [{ view := ⟨stream, .asynchronous .eventual⟩ }] } }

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
