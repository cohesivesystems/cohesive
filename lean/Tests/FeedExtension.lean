import Examples.LoadSearch

/-! A downstream provider implemented outside the SDK. -/
open Cohesive LoadSearch

structure FixtureSettings where
  reference : String
  deriving Lean.ToJson

def fixture : Adapter FixtureSettings FeedCapabilities :=
  ⟨⟨changeFeedFamily, ⟨"example/fixture", 1⟩, ⟨"example/reference", 1⟩, ⟨"fixture", false, {
    guarantees := [.afterImage, .beforeImage, .checkpointReplay, .deletes, .everyMutation, .inputOrder]
    maxChanges := 1
    retentionMs? := some 60000 }⟩⟩⟩

def fixtureFeed (t : Portable.Wire.Placement.RootedTable) :=
  changeFeed (ChangeFeedProvider.define t fixture ⟨"from extension"⟩ fun _ => pure [])

def localSearch := { LoadSearch.changes with
    name := "fixture"
    settlement := .cursor
    requirements := { minRetentionMs := 60000 } }
def placed := localSearch.realize {
  source := .feeds ([loadsTable, stopsTable, directory].map fixtureFeed)
  publication := .postgres "warehouse"
}

#guard placed.isOk
#guard (fixture.select ⟨"other", 1⟩ ⟨"X"⟩).toOption.isNone
#guard (LoadSearch.changes.realize {
  source := .feeds ([loadsTable, stopsTable, directory].map fixtureFeed)
  publication := .postgres "warehouse" }).toOption.isNone

-- One provider revision cannot claim different settings schemas across feeds.
#guard (do
  let other : Adapter FixtureSettings FeedCapabilities := { fixture with profile.schema.revision := 2 }
  let altered := changeFeed (ChangeFeedProvider.define directory other ⟨"X"⟩ fun _ => pure [])
  localSearch.realize {
    source := .feeds [fixtureFeed loadsTable, fixtureFeed stopsTable, altered]
    publication := .postgres "warehouse"
  }) matches .error "conflicting profile for example/fixture"

-- A checkpoint retention requirement must preserve the existing obligation
-- to keep pending work until settlement on the three input flows.
#guard localSearch.graph.toOption.any fun (_, flows) =>
  (flows.filter fun f => f.declaration.requires.recovery == .untilSettled).size == 3
#guard localSearch.lower.toOption.any (·.requirements? == some localSearch.requirements)
#guard ({ minPageCapacity := 0 } : FeedRequirements).gaps fixture.profile.capabilities.delivery matches
  [.invalidDemand _]
#guard ({ minPageCapacity := 101 } : FeedRequirements).normalize.isOk == false
#guard ({ minRetentionMs := 2^64 } : FeedRequirements).normalize.isOk == false
#guard ({ guarantees := [.deletes, .deletes] } : FeedRequirements).normalize.isOk == false
#guard (do
  let a ← { localSearch with requirements.guarantees := [.inputOrder, .deletes] }.lower
  let b ← { localSearch with requirements.guarantees := [.deletes, .inputOrder] }.lower
  return Lean.toJson a == Lean.toJson b) matches .ok true

def transactionPages : FeedRequirements := { guarantees := [.transactionAligned] }
#guard transactionPages.gaps Postgres.pgoutput.profile.capabilities.delivery == []
#guard transactionPages.gaps Mongo.stream.profile.capabilities.delivery == [.missing .transactionAligned]
#guard { LoadSearch.changes with requirements := transactionPages }.realize {
  source := .feeds feeds, publication := .postgres "warehouse" } matches
    .error "feed facilities input facilities via mongodb/change-stream@1: feed.guaranteeUnavailable \"transactionAligned\""
#guard { localSearch with requirements := transactionPages }.realize {
  source := .postgres "catalog", publication := .postgres "warehouse" } matches .error _
#guard { localSearch with requirements := { guarantees := [.retainedStart] } }.realize {
  source := .postgres "catalog", publication := .postgres "warehouse" } matches .ok _

-- Export the same admission decisions to the external Rust adapter test.
-- An extension can state weaker capabilities but cannot weaken a plan.
private def cases : List (FeedRequirements × FeedDelivery) :=
  let d := fixture.profile.capabilities.delivery
  let r := localSearch.requirements
  let weak := d.guarantees.map fun fact =>
    (r, { d with guarantees := d.guarantees.erase fact })
  weak ++ [
    (r, d),
    ({ r with minRetentionMs := 60001 }, d),
    (r, { d with retentionMs? := none }),
    ({ r with minPageCapacity := 2 }, d),
    (transactionPages, d),
    ({ r with minPageCapacity := 2, guarantees := [.transactionAligned] },
      { d with retentionMs? := some 59999 }),
    (r, { d with maxChanges := 0 }),
    (r, { d with maxChanges := 101 }),
    (r, { d with retentionMs? := some 0 }),
    (r, { d with guarantees := d.guarantees.reverse }),
    (r, { d with guarantees := d.guarantees ++ [.inputOrder] })]

def main : IO Unit := do
  IO.println (Lean.toJson fixture.profile).compress
  IO.println (Lean.toJson (← IO.ofExcept placed)).compress
  for (r, d) in cases do
    let outcome := match r.check d "feed facilities input facilities via example/fixture@1" with
      | .ok _ => ""
      | .error msg => msg
    IO.println (Lean.toJson (r, d, outcome)).compress
