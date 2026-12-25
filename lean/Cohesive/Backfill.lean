import Cohesive.Relations.Rooted

/-! A backfill consumes an immutable, complete batch in ascending ordinal order.
One source record projects to one row in every output. The progress cursor
and the rows belong to the same commit on the coordinator. -/
namespace Cohesive.Infra
open Portable

/-- An exact catalog relation and the projected source fields to append. -/
def appendTo (target : Entity s) (fields : RecordProjection row) :
    IR.Ref × RecordProjection row :=
  (⟨target.id, target.revision⟩, fields)

/-- Deployment-owned, resumable import from a coordinator table. -/
structure Backfill where
  /-- Stable import identity. -/
  id : String
  /-- Exact revision of the source and destination contract. -/
  revision : Nat
  /-- Authoring span for diagnostics. -/
  source : String
  /-- Required flat fields of each input row. -/
  row : Shape
  /-- Public coordinator table, immutable for the lifetime of each job. -/
  table : String
  /-- Batch identity from the request. -/
  batch : Path row text
  /-- Unique within a batch. Ordinals need not be contiguous or positive. -/
  ordinal : Path row integer
  /-- One explicit write grant per catalog relation. -/
  outputs : List (IR.Ref × RecordProjection row)
  /-- GET status, PUT rate and POST pause/resume under this keyed route. -/
  path : String
  /-- Inclusive upper limit for the requested number of source records per second. -/
  maxRate : Nat

/-- Portable checked slots and projections. Resource names and credentials stay separate. -/
structure BackfillPlan where
  /-- Versioned import identity. -/
  target : IR.Ref
  /-- Source location. -/
  source : String
  /-- Required source columns. -/
  input : Wire.Layout
  /-- Immutable input relation. -/
  table : String
  /-- Required text batch key. -/
  batch : String
  /-- Ordered integer cursor. -/
  ordinal : String
  /-- Append projections in declaration order. -/
  outputs : List (IR.Ref × List (String × String))
  /-- Keyed job route. -/
  path : String
  /-- Inclusive positive rate ceiling. -/
  maxRate : Nat
  deriving Lean.ToJson

/-- An active job may be paused. Completion is terminal. -/
inductive BatchState where
  /-- The next claim may run when due. -/
  | Running
  /-- No new claims until explicitly resumed. -/
  | Paused
  /-- The last ordinal and all projections have committed. -/
  | Completed
  deriving Lean.ToJson

/-- Body of an import start or rate adjustment. -/
structure BatchRate where
  /-- Tickets per second. -/
  rowsPerSecond : Nat
  deriving Lean.ToJson

/-- Observed only at committed ticket boundaries. -/
structure BatchStatus where
  /-- Effective source records per second. -/
  rowsPerSecond : Nat
  /-- Stable identity supplied in the route. -/
  batchId : String
  /-- Current durable state. -/
  state : BatchState
  /-- Number of fully committed inputs. -/
  imported : Nat
  /-- Fixed at initial admission. -/
  total : Nat
  deriving Lean.ToJson

private def identifier (s : String) :=
  !s.trimAscii.isEmpty && s.utf8ByteSize <= 63 && !s.contains '\x00'

/-- Project direct typed fields and reject unknown or ambiguous assignments. -/
def Backfill.lower (b : Backfill) : Except String BackfillPlan := do
  unless !b.id.isEmpty && !b.source.isEmpty && b.revision > 0 && b.revision < 2^53 &&
      identifier b.table && Get.validPath b.path && !b.path.contains "//" &&
      !b.path.endsWith "/" && b.maxRate > 0 && b.maxRate < 2^31 do
    throw "invalid backfill identity, table, path or rate"
  let some batch := b.batch.directName | throw "expected direct batch key"
  let some ordinal := b.ordinal.directName | throw "expected direct ordinal"
  let (fields, _) ← (Wire.fields false b.row).run {}
  unless fields.all (fun (n,k) => identifier n && (k matches .integer | .text | .flag)) do
    throw "expected primitive backfill fields"
  let outputs ← b.outputs.mapM fun (target, projection) => do
    let columns ← Rooted.directColumns projection
    if columns.isEmpty then throw "empty backfill projection"
    return (target, columns)
  let ids := outputs.map (·.1.id)
  if ids.isEmpty || ids.eraseDups != ids then throw "expected distinct backfill outputs"
  return ⟨⟨b.id, b.revision⟩, b.source, fields, b.table, batch, ordinal, outputs, b.path, b.maxRate⟩

/-- Compare destination types with the linked catalog, excluding synthetic selectors. -/
def BackfillPlan.checkOutput (b : BackfillPlan) (target : IR.Ref) (fields : Wire.Layout) :
    Except String Unit := do
  let some assignments := b.outputs.lookup target | return
  unless assignments.length == fields.length do throw s!"incomplete backfill output {target.id}"
  for (name, field) in assignments do
    match fields.lookup name, b.input.lookup field with
    | some .integer, some .integer | some .text, some .text | some .flag, some .flag => pure ()
    | _, _ => throw s!"invalid backfill assignment {target.id}.{name} from {field}"

end Cohesive.Infra
