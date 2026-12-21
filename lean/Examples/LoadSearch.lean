import Cohesive.Adapters.ChangeFeed
import Cohesive.Syntax.Relation

/-! One projection for backfill, retained replay and live change streams. -/
namespace LoadSearch
open Cohesive
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax

/-- Root keyed by the dispatch load ID. -/
def Load := shape { id : text, reference : text }
/-- A visit may move between loads while retaining its local ID. -/
def Stop := shape { id : text, loadId : text, sequence : integer, facilityId : text }
/-- Directory entries can arrive after their referencing stops. -/
def Facility := shape { id : text, name : text }
/-- The complete logical snapshot, independent of storage. -/
def Inputs := shape {
  loads : .collection Load, stops : .collection Stop, facilities : .collection Facility
}
/-- A visit with an optional directory match. -/
def Item := shape { Id : text, Sequence : integer, FacilityName : .nullable .text }
/-- One search result per load, including loads without stops. -/
def Document := shape { Id : text, Reference : text, Stops : .collection Item }

/-- Join stops to the directory without discarding unresolved references. -/
def visits : Rooted.Relation Inputs Item := relation Inputs {
  from s in stops key s.id
  select {
    Id := s.id,
    Sequence := s.sequence,
    FacilityName := lookup optional f in facilities key f.id via s.facilityId select f.name
  }
}

/-- Collect ordered visits under their current owner. -/
def search : Rooted.Relation Inputs Document := relation Inputs {
  from l in loads key l.id
  select {
    Id := l.id,
    Reference := l.reference,
    Stops := collect {
      from s of visits
      where s.loadId == l.id
      orderBy s.sequence asc
    }
  }
}

/-- The PostgreSQL root table in the operations database. -/
def loadsTable := search.postgres (path% loads) "ops" "loads"
/-- Map physical snake-case columns to the stop shape. -/
def stopsTable := search.postgres (path% stops) "ops" "stops" [("loadId","load_id"),("facilityId","facility_id")]
/-- Relational inputs shared with backfill. -/
def tables := [loadsTable, stopsTable]
/-- Use the MongoDB document key as the Facility ID. -/
def directory := search.mongo (path% facilities) "directory" "facilities" [("id","_id"),("name","Name")]

/-- Only the two SQL inputs require feedback. Facility progress is a cursor. -/
def changes := subscription "load_search" {
  source := "dispatch"
  maintain := .view search ⟨"load/search", 2⟩ "Examples/LoadSearch.lean"
  settlement := .selected ["loads", "stops"]
}

/-- Read two single-table publications and the Facility collection directly. -/
def feeds : List ChangeFeedBinding := [
  changeFeed (Postgres.logicalReplication loadsTable {
    publication := "loads_pub", slot := "loads_search"
  }) (id := "load-events"),
  changeFeed (Postgres.logicalReplication stopsTable {
    publication := "stops_pub", slot := "stops_search"
  }),
  changeFeed (Mongo.changeStream directory)
]

/-- All three positions share a PostgreSQL commit with the search documents. -/
def capture : Portable.Wire.Runtime.SubscriptionPlacement ChangeFeedProvider := {
  source := .feeds feeds
  publication := .postgres "warehouse"
}

/-- Admission checks the same binding inspected by `changes.channels capture`. -/
def deployment := changes.realize capture

end LoadSearch
