import Examples.Reassignment

/-! Check independent composition and admission before installing capture. -/
namespace Picking
open Cohesive Cohesive.Infra Cohesive.Storage

private def history := History.extend (extend Remainder.deployment)
private def tested := reassignment (cutover history)
private def accepts (stores : List ChangeStore) : Bool :=
  let d := { tested with infrastructure := { tested.infrastructure with
    changeStores? := some stores } }
  d.assurance.toOption.isSome

#guard tested.assurance.toOption.isSome
#guard !accepts []
#guard !accepts [⟨reviews, none⟩, ⟨reviews, none⟩]
#guard !accepts [⟨reviews, some "/warehouse-consumers/search"⟩]
#guard !accepts [⟨{ reviews with maintenance := .transactional }, none⟩]
#guard !accepts [⟨{ reviews with stream.target.revision := 2 }, none⟩]

-- A second application can retain a different fact without publishing pages.
private def relocations := changes "warehouse/relocations" 1 Assignment fun old new => {
  where old.location != new.location
  select { site := new.location, former := old.location }
}
private def standalone (stream : ChangeStream) : Deployment :=
  { history with infrastructure := { history.infrastructure with
      changeStores? := some [{ view := ⟨stream, .asynchronous .eventual⟩ }] } }

#guard (standalone relocations).assurance.toOption.isSome
#guard (standalone { relocations with changed := "priority" }).assurance.toOption.isNone
#guard (standalone { relocations with changed := "partition" }).assurance.toOption.isNone
#guard (standalone { relocations with columns := [⟨"id", .before, "location"⟩] }).assurance.toOption.isNone
#guard (standalone { relocations with subject.revision := 99 }).assurance.toOption.isNone
private def row (site : String) := [("location", site)]
#guard (relocations.observe (row "A") (row "B")).toOption ==
  some (some [("site", "B"), ("former", "A")])
#guard (relocations.observe (row "A") (row "A")).toOption == some none
#guard (relocations.observe [] (row "A")).toOption.isNone
end Picking
