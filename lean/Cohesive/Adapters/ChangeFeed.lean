import Cohesive.Relations.Synchronization

/-! Built-in change feed adapters. Each declaration owns its settings,
operating constraints and resource claims. -/
namespace Cohesive
open Portable

namespace Postgres

/-- Single-table publication and dedicated permanent slot. -/
structure LogicalReplication where
  /-- Unfiltered publication with full replica identity. -/
  publication : String
  /-- Exclusive logical replication slot. -/
  slot : String
  deriving Lean.ToJson

/-- Complete transaction images, followed by explicit LSN feedback. -/
def pgoutput : Adapter LogicalReplication FeedCapabilities :=
  ⟨⟨changeFeedFamily, ⟨"postgres/pgoutput", 1⟩, ⟨"postgres/logical-replication", 1⟩,
    ⟨"postgres", true, {
      guarantees := [.afterImage, .beforeImage, .checkpointReplay, .deletes, .everyMutation,
        .inputOrder, .transactionAligned]
      maxChanges := Wire.Runtime.syncLimit }⟩⟩⟩

/-- Bind one mapped PostgreSQL table. Both names must be exclusive in the resource. -/
def logicalReplication (table : Wire.Placement.RootedTable) (settings : LogicalReplication) :
    ChangeFeedProvider :=
  ChangeFeedProvider.define table pgoutput settings fun input => do
    Rooted.checkPostgres table input
    for n in [settings.publication, settings.slot] do
      if n.isEmpty || n.utf8ByteSize > 63 ||
          !n.toList.all (fun c => c.isLower || c.isDigit || c == '_') then
        throw s!"invalid replication identifier for {table.input}"
    return [("publication", settings.publication), ("slot", settings.slot)]

end Postgres

namespace Mongo

/-- Required pre/post images and a resumable token. No external receipt. -/
def stream : Adapter Wire.Runtime.Object FeedCapabilities :=
  ⟨⟨changeFeedFamily, ⟨"mongodb/change-stream", 1⟩, ⟨"mongodb/empty", 1⟩,
    ⟨"mongodb", false, {
      guarantees := [.afterImage, .beforeImage, .checkpointReplay, .deletes, .everyMutation, .inputOrder]
      maxChanges := 1 }⟩⟩⟩

/-- Bind one collection. This profile accepts no additional settings. -/
def changeStream (table : Wire.Placement.RootedTable) : ChangeFeedProvider :=
  ChangeFeedProvider.define table stream {} fun input => do
    Rooted.checkMongo table input
    return []

end Mongo
end Cohesive
