import Examples.LoadSearch

/-! A downstream provider implemented outside the SDK. -/
open Cohesive LoadSearch

structure FixtureSettings where
  reference : String
  deriving Lean.ToJson

def fixture : Adapter FixtureSettings FeedCapabilities :=
  ⟨⟨changeFeedFamily, ⟨"example/fixture", 1⟩, ⟨"example/reference", 1⟩, ⟨"fixture", false⟩⟩⟩

def fixtureFeed (t : Portable.Wire.Placement.RootedTable) :=
  changeFeed (ChangeFeedProvider.define t fixture ⟨"from extension"⟩ fun _ => pure [])

def localSearch := { LoadSearch.changes with name := "fixture", settlement := .cursor }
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

def main : IO Unit := do
  IO.println (Lean.toJson fixture.profile).compress
  IO.println (Lean.toJson (← IO.ofExcept placed)).compress
