import Examples.LoadSearch
import Cohesive.Adapters.ChangeFeed
import Cohesive.Relations.Rooted
import Cohesive.Syntax.Relation
import Cohesive.Relations.Batched

/-! Shared cases for named and inline projection, lowering and Rust execution. -/
open Cohesive
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax

open LoadSearch

def inlineSearch := relation Inputs {
  from l in loads key l.id
  select {
    Id := l.id, Reference := l.reference,
    Stops := collect {
      from s in stops key s.id where s.loadId == l.id orderBy s.sequence asc
      select {
        Id := s.id, Sequence := s.sequence,
        FacilityName := lookup optional f in facilities key f.id via s.facilityId select f.name
      }
    }
  }
}

example : inlineSearch = search := rfl

def sample (facilities : List (Record Facility)) : Record Inputs :=
  ([("A", "one", ()), ("B", "empty", ())],
   [("x", "A", 2, "late", ()), ("b", "A", 1, "east", ()), ("a", "A", 1, "east", ())],
   facilities, ())

def populated := sample [("east", "Pier", ())]
def duplicate := sample [("east", "Pier", ()), ("east", "Pier", ())]
#guard search.eval populated matches .ok [
  ("A","one",[("a",1,some "Pier",()), ("b",1,some "Pier",()), ("x",2,none,())],()),
  ("B","empty",[],())]
#guard search.eval duplicate matches .error _
#guard (search.projection.prepare populated).access == [.hash .text]

example (db : Record Inputs) :
    (search.projection.prepare db).runBatched (search.root.read db) 2 (by decide) =
      search.projection.applyAll db (search.root.read db) :=
  search.projection.indexed_exact db _ _ _

-- The same declaration drives an ordered snapshot on its own.
#guard visits.eval populated matches .ok [
  ("x",2,none,()), ("b",1,some "Pier",()), ("a",1,some "Pier",())]
#guard visits.eval duplicate matches .error _
#guard (visits.projection.prepare populated).access == [.hash .text]
example (db : Record Inputs) :
    (visits.projection.prepare db).runBatched (visits.root.read db) 2 (by decide) =
      visits.projection.applyAll db (visits.root.read db) :=
  visits.projection.indexed_exact db _ _ _

-- Group before validating the child key. The same id can occur under two
-- different owners even though it cannot drive a global selection.
def scopedIds : Record Inputs :=
  ([("A", "one", ()), ("B", "two", ())],
   [("a", "A", 1, "east", ()), ("a", "B", 3, "late", ())],
   [("east", "Pier", ())], ())
#guard visits.eval scopedIds matches .error _
#guard search.eval scopedIds matches .ok [
  ("A","one",[("a",1,some "Pier",())],()), ("B","two",[("a",3,none,())],())]

-- Reuse a relation which itself collects a relation. No implicit flattening
-- is permitted for the one-level portable profile.
def peers := relation Inputs {
  from s in stops key s.id
  select { Id := s.id, Peers := collect {
    from other of visits where other.loadId == s.loadId orderBy other.sequence asc
  } }
}

def timelines := relation Inputs {
  from l in loads key l.id
  select { Id := l.id, Stops := collect {
    from s of peers where s.loadId == l.id orderBy s.sequence asc
  } }
}
#guard timelines.eval scopedIds matches .ok [
  ("A",[("a",[("a",1,some "Pier",())],())],()),
  ("B",[("a",[("a",3,none,())],())],())]
#guard timelines.mapping "timeline" 1 "test" matches
  .error "Stops.Peers: rooted execution supports one collection level"

-- An inline selection can refer to the immediate parent.
def labelled := relation Inputs {
  from l in loads key l.id
  select { Stops := collect {
    from s in stops key s.id where s.loadId == l.id orderBy s.sequence asc
    select { Ref := l.reference, Id := s.id }
  } }
}
#guard labelled.eval scopedIds matches .ok [
  ([("one","a",())],()), ([("two","a",())],())]
#guard labelled.mapping "labels" 1 "test" matches .error _

def repeated := relation Inputs {
  from l in loads key l.id
  select { Stops := collect {
    from s in stops key s.id where s.loadId == l.id orderBy s.sequence asc
    select {
      Name := lookup optional f in facilities key f.id via s.facilityId select f.name,
      Key := lookup optional f in facilities key f.id via s.facilityId select f.id
    }
  } }
}

#guard (do
  let m ← repeated.mapping "test" 1 "test"
  let p ← m.lower
  let [child] := p.children | throw "child"
  let some [edge] := child.optional? | throw "lookup"
  return edge.input.columns) matches .ok [("Name", "name"), ("Key", "id")]

/-- error: row 'l' is not in scope -/
#guard_msgs in
example := relation Inputs {
  from s in stops key s.id select { Bad := l.id }
}

def stopRows : Path Inputs (.collection Stop) := path% stops
def facilityRows : Path Inputs (.collection Facility) := path% facilities
def loadRows : Path Inputs (.collection Load) := path% loads
def a : Record Stop := ("x","Z",10,"east",())
def b : Record Stop := ("x","Q",-2,"shared",())

#guard (do
  let m ← search.mapping "load/search" 2 "test"
  m.affected stopRows (.update a b)) matches .ok ["Z", "Q"]

#guard (do
  let m ← search.mapping "load/search" 2 "test"
  m.affected (db := Inputs) (row := Facility) (path% facilities) (.delete ("east","Pier",())))
  matches .error _

private def delivery (m : Rooted.Mapping Load) (source : Path Inputs (.collection row))
    (c : Rooted.Change row) : IO Unit := do
  let wire ← IO.ofExcept (c.toWire source)
  let keys ← IO.ofExcept (m.impact source c)
  IO.println (Lean.toJson (wire, keys)).compress

-- The same Load Search relation is also an incremental state consumer.
def syncSearch := subscription "search" {
  maintain := .view search ⟨"load/search", 2⟩ "test"
  source := "loads"
  settlement := .explicit
}

#guard syncSearch.graph.toOption.any fun (nodes, flows) =>
  nodes.size == 12 && flows.size == 11

-- Only PostgreSQL inputs receive acknowledgement flows.
#guard LoadSearch.deployment.isOk
#guard LoadSearch.changes.realize {
  source := .feeds feeds, publication := .postgres "directory" } matches .error _
#guard LoadSearch.changes.graph.toOption.any fun (nodes, flows) =>
  nodes.size == 11 && flows.size == 10
#guard { LoadSearch.changes with settlement := .selected ["loads", "loads"] }.lower.toOption.isNone
#guard { LoadSearch.changes with settlement := .selected ["missing"] }.lower.toOption.isNone
#guard { LoadSearch.changes with settlement := .explicit }.realize {
  source := .feeds feeds, publication := .postgres "warehouse" } matches .error _
#guard LoadSearch.changes.realize {
  source := .feeds feeds.tail, publication := .postgres "warehouse" } matches .error _
#guard LoadSearch.changes.realize {
  source := .feeds (changeFeed (Postgres.logicalReplication loadsTable { publication := "loads_pub", slot := "stops_search" }) :: feeds.tail)
  publication := .postgres "warehouse" } matches .error _
#guard LoadSearch.changes.realize {
  source := .feeds (changeFeed (Postgres.logicalReplication loadsTable { publication := "loads_pub", slot := "bad.slot" }) :: feeds.tail)
  publication := .postgres "warehouse" } matches .error _

-- Reordering registrations cannot change the admitted bytes or the poll order.
#guard (do
  let a ← LoadSearch.deployment
  let b ← { LoadSearch.changes with settlement := .selected ["stops", "loads"] }.realize {
    source := .feeds feeds.reverse, publication := .postgres "warehouse" }
  return (Lean.toJson a).compress == (Lean.toJson b).compress) matches .ok true
#guard LoadSearch.changes.realize {
  source := .feeds (changeFeed (Postgres.logicalReplication loadsTable { publication := "loads_pub", slot := "loads_search" }) "stops" :: feeds.tail)
  publication := .postgres "warehouse" } matches .error "duplicate change feed ID stops for inputs loads and stops"
#guard LoadSearch.changes.realize {
  source := .feeds (changeFeed (Postgres.logicalReplication loadsTable { publication := "loads_pub", slot := "loads_search" }) "bad/id" :: feeds.tail)
  publication := .postgres "warehouse" } matches .error _

private def replaySearch : IO Unit := do
  let late : Record Facility := ("late", "New", ())
  let old : Record Stop := ("x", "A", 2, "late", ())
  let moved : Record Stop := ("x", "B", 2, "late", ())
  let changed : Record Facility := ("late", "Updated", ())
  let page₁ ← IO.ofExcept (Synchronization.page facilityRows 1 [.insert late])
  let page₂ ← IO.ofExcept (Synchronization.page stopRows 1 [.update old moved])
  let page₃ ← IO.ofExcept (Synchronization.page facilityRows 2 [.update late changed])
  let page₄ ← IO.ofExcept (Synchronization.page facilityRows 3 [.delete changed])
  let page₅ ← IO.ofExcept (Synchronization.page loadRows 1 [.delete ("B", "empty", ())])
  let pages := [page₁, page₂, page₃, page₄, page₅]
  let movedDb := stopRows.write (moved :: populated.2.1.tail) populated
  let snapshots := [populated, sample [late, ("east", "Pier", ())],
    facilityRows.write (late :: populated.2.2.1) movedDb,
    facilityRows.write (changed :: populated.2.2.1) movedDb, movedDb,
    loadRows.write [("A", "one", ())] movedDb]
  IO.println (Lean.toJson (← IO.ofExcept (Synchronization.replay (db := Inputs) populated pages))).compress
  for db in snapshots do
    let rows ← IO.ofExcept (search.eval db)
    IO.println (encodeValue (.collection Document) rows).compress

def main (args : List String) : IO Unit := do
  let m ← IO.ofExcept (search.mapping "load/search" 2 "test")
  if args == ["readers"] then
    for reader in [LoadSearch.numbers, LoadSearch.keys] do
      let deployed ← IO.ofExcept (reader.realize {
        source := .postgres "events"
        publication := .postgres "warehouse"
      })
      IO.println (Lean.toJson deployed).compress
    return
  if args == ["streams"] then return ← IO.println (← IO.ofExcept syncSearch.streamRefs).compress
  if args == ["subscription"] then
    let deployment ← IO.ofExcept (syncSearch.realize {
      source := .postgres "events"
      publication := .postgres "warehouse"
    })
    return ← IO.println (Lean.toJson deployment).compress
  if args == ["sync"] then return ← replaySearch
  if args == ["changes"] then
    for change in [Rooted.Change.insert a, .delete b, .update a b, .update b a,
        .update a ("x","Z",-2,"shared",())] do
      delivery m stopRows change
    let first : Record Load := ("A","first",())
    for change in [Rooted.Change.insert first, .delete first,
        .update first ("A","edited",()), .update first ("B","moved",())] do
      delivery m loadRows change
    let east : Record Facility := ("east", "Pier", ())
    for change in [Rooted.Change.insert east, .delete east, .update east ("east","Bay",()),
        .update east ("west","Bay",())] do
      delivery m facilityRows change
    return
  for invalid in [[], [directory, directory], [{directory with domain := "ops"}],
      [{directory with rename := []}], [{directory with rename := [("id","_id"),("name","a.b")]}]] do
    if (m.backfill tables 5 20 invalid).isOk then throw (IO.userError "invalid binding admitted")
  m.exportBackfill tables 5 20 [directory]
  for db in [populated, sample [], sample [("east", "", ()), ("late", "New", ())], duplicate, scopedIds] do
    IO.println (encode Inputs db).compress
    match search.eval db with
    | .ok rows => IO.println (encodeValue (.collection Document) rows).compress
    | .error _ => IO.println "null"
  IO.println ""
  let standalone ← IO.ofExcept (visits.mapping "stop/visits" 1 "test")
  let stopTable := visits.postgres (path% stops) "ops" "stops"
    [("loadId","load_id"),("facilityId","facility_id")]
  standalone.exportBackfill [stopTable] 5 20 [directory]
  for db in [populated, sample [], duplicate, scopedIds] do
    IO.println (Lean.Json.mkObj [
      ("stops", encodeValue (.collection Stop) db.2.1),
      ("facilities", encodeValue (.collection Facility) db.2.2.1)]).compress
    match visits.eval db with
    | .ok rows => IO.println (encodeValue (.collection Item) rows).compress
    | .error _ => IO.println "null"
