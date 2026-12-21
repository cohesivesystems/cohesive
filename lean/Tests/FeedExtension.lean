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

def fixtureFeed (delivery : FeedDelivery) (t : Portable.Wire.Placement.RootedTable) :=
  let adapter : Adapter FixtureSettings FeedCapabilities := { fixture with profile.capabilities.delivery := delivery }
  changeFeed (ChangeFeedProvider.define t adapter ⟨"from extension"⟩ fun _ => pure [])

def localSearch := { LoadSearch.changes with
    name := "fixture"
    settlement := .cursor
    requirements := { minRetentionMs := 60000 } }

def placement (delivery : FeedDelivery) : Portable.Wire.Runtime.SubscriptionPlacement ChangeFeedProvider := {
  source := .feeds ([directory, loadsTable, stopsTable].map (fixtureFeed delivery))
  publication := .postgres "warehouse"
}

def placed := localSearch.realize (placement fixture.profile.capabilities.delivery)

#guard placed.isOk

-- Losing ordered positions rejects exactly the change direction in each
-- cursor-only binding, even with a declared retention duration.
private def unordered : FeedDelivery :=
  let d := fixture.profile.capabilities.delivery
  { d with guarantees := d.guarantees.erase .inputOrder }
#guard (localSearch.channels (placement unordered)).toOption.any fun reports =>
  reports.length == 3 && reports.all fun p =>
    !p.accepted && p.gaps == [.missing .inputOrder] &&
    p.channel.alternatives.any fun a =>
      a.rejections.map (·.reason) == #[.missing .occurrenceIdentity,
        .order (.named p.input) .unordered, .history 60000 none] &&
      a.rejections.all (fun gap => p.channel.flows == #[gap.flow])

#guard (fixture.select ⟨"other", 1⟩ ⟨"X"⟩).toOption.isNone
#guard (LoadSearch.changes.realize (placement fixture.profile.capabilities.delivery)).toOption.isNone

-- One provider revision cannot claim different settings schemas across feeds.
#guard (do
  let other : Adapter FixtureSettings FeedCapabilities := { fixture with profile.schema.revision := 2 }
  let altered := changeFeed (ChangeFeedProvider.define directory other ⟨"X"⟩ fun _ => pure [])
  let bind := fixtureFeed fixture.profile.capabilities.delivery
  localSearch.realize {
    source := .feeds [bind loadsTable, bind stopsTable, altered]
    publication := .postgres "warehouse"
  }) matches .error "conflicting profile for example/fixture"

-- A checkpoint retention requirement must preserve the existing obligation
-- to keep pending work until settlement on the three input flows.
#guard localSearch.graph.toOption.any fun (_, flows) =>
  (flows.filter fun f => f.declaration.requires.recovery == .untilSettledAndReplay 60000).size == 3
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
    ({}, d),
    ({ r with guarantees := [.inputOrder, .deletes] }, d),
    ({ r with guarantees := [.deletes, .deletes] }, d),
    ({ r with guarantees := [.inputOrder, .deletes, .inputOrder] }, d),
    ({ r with minPageCapacity := 0 }, d),
    ({ r with minPageCapacity := 101 }, d),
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

-- Store the canonical wire demand on success. For invalid authoring input
-- replay the rejected values to check Rust admission on a tampered artifact.
private structure AdmissionCase where
  delivery : FeedDelivery
  requirements? : Option FeedRequirements := none
  registrationError? : Option String := none
  loadError? : Option String := none
  deriving Lean.ToJson

private def vector (r : FeedRequirements) (d : FeedDelivery) : AdmissionCase :=
  let consumer := { localSearch with requirements := r }
  match consumer.lower with
  | .error msg => { delivery := d, requirements? := some r, loadError? := some msg }
  | .ok spec =>
    let base : AdmissionCase := { delivery := d, requirements? := spec.requirements? }
    match r.gaps d with
    | [gap@(.invalid _)] => { base with registrationError? := some (toString gap) }
    | _ =>
      match consumer.realize (placement d) with
      | .error msg => { base with loadError? := some msg }
      | .ok _ => base

def main : IO Unit := do
  IO.println (Lean.toJson fixture.profile).compress
  IO.println (Lean.toJson (← IO.ofExcept placed)).compress
  for (r, d) in cases do
    IO.println (Lean.toJson (vector r d)).compress
