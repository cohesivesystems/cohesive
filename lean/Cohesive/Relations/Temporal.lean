import Cohesive.Portable.RowComputation
import Cohesive.Relations.Plan

/-!
# Relations over committed occurrences

Two logical coordinates describe when a fact applies and when it became
known. Neither is an occurrence ID or delivery cursor. One reference
evaluation uses a single application, partition and exact clock domain.
-/
namespace Cohesive.Temporal
open Portable Storage

/-- Exact coordinates within the source's declared logical time domain. -/
structure Time where
  /-- When the fact applies. Late observations can refer to earlier times. -/
  effective : Nat
  /-- Authoritative recording coordinate, stable across redelivery. -/
  recorded : Nat
  deriving BEq, Lean.ToJson

/-- Select effective times in [start, stop) using only facts known through
the inclusive recording cut. Equal bounds give a valid empty interval. -/
structure Window where
  /-- First included effective tick. -/
  start : Nat
  /-- First excluded effective tick. -/
  stop : Nat
  /-- Latest visible transaction coordinate. -/
  knownThrough : Nat
  /-- Reversed bounds cannot masquerade as an empty result. -/
  valid : start ≤ stop := by decide

/-- Membership never relies on arrival order or the host clock. -/
def Window.contains (w : Window) (t : Time) : Bool :=
  w.start <= t.effective && t.effective < w.stop && t.recorded <= w.knownThrough

/-- One immutable input. The event's publisher or the change projection
is part of the source. Preserve the original row for replay checks. -/
structure Occurrence where
  /-- Exact owning program. -/
  scope : IR.Ref
  /-- Trusted source partition. -/
  partition : String
  /-- Stable emission or update identity within this source. -/
  occurrence : String
  /-- Effective and recording coordinates supplied by the authority. -/
  time : Time
  /-- Exact typed source, including the publisher for a named event. -/
  stream : Stream
  /-- Original row before selection or projection. -/
  payload : Record stream.fields

/-- Supply only emissions that the repository has actually committed. -/
def Occurrence.committed {root : Entity s} {cmd : Schema} {result : EnumSchema}
    {events : List EventContract} (scope : IR.Ref) (partition occurrence : String)
    (time : Time) (producer : Portable.Transition root cmd result (.named events))
    (fact : Emitted events Record) : Occurrence :=
  ⟨scope, partition, occurrence, time,
    .published fact.contract (some ⟨producer.id, producer.revision⟩), fact.payload⟩

private def updateRow : (columns : List ChangeColumn) → List (String × String) →
    Except String (Record (ChangeColumn.layout columns))
  | [], [] => pure ()
  | c :: cs, (label, value) :: rest => do
    unless label == c.label do throw "unexpected change field"
    return (value, ← updateRow cs rest)
  | _, _ => throw "change projection arity mismatch"

/-- Reuse the change feed's own predicate and field selection. An unchanged
row produces no occurrence. -/
def Occurrence.changed (scope : IR.Ref) (partition occurrence : String)
    (time : Time) (projection : UpdateProjection) (before after : List (String × String)) :
    Except String (Option Occurrence) := do
  let some values ← projection.observe before after | return none
  return some ⟨scope, partition, occurrence, time, .updates projection,
    ← updateRow projection.columns values⟩

/-- A projection cannot change or create a delivery identity. -/
structure Row (fields : Shape) where
  /-- Original source occurrence with both time coordinates. -/
  origin : Occurrence
  /-- Visible result of the relational computation. -/
  value : Record fields

/-- A complete immutable reference snapshot known at one transaction tick.
An open end is explicit. A correction supplies a replacement snapshot for
its own effective interval, including an empty snapshot for deletion. -/
structure Version (db : Catalog) where
  /-- Inclusive effective start. -/
  start : Nat
  /-- Exclusive end, or no upper bound. -/
  stop : Option Nat
  /-- Time of recording, in the occurrence's clock domain. -/
  recorded : Nat
  /-- Partition filtering remains the responsibility of the catalog plan. -/
  snapshot : db.Snapshot

/-- Failure to pin one complete version or to evaluate its catalog query. -/
inductive LookupError where
  /-- A malformed interval is never an empty snapshot. -/
  | invalidInterval
  /-- No visible complete snapshot. -/
  | missing
  /-- More than one complete replacement at the selected coordinate. -/
  | ambiguous
  /-- The ordinary query failed, including any cardinality violation. -/
  | query (reason : Catalog.QueryError)
  deriving DecidableEq

/-- Choose the latest complete replacement visible at the original recording
cut, never at retry time. Ties at the winning tick are order-independent. -/
def Time.snapshotAt {db : Catalog} (t : Time) (history : List (Version db)) :
    Except LookupError db.Snapshot := do
  let mut winner : Option (Version db) := none
  let mut tied := false
  for v in history do
    if v.stop.any (· < v.start) then throw .invalidInterval
    if v.start > t.effective || v.stop.any (· ≤ t.effective) || v.recorded > t.recorded then
      continue
    if let some prior := winner then
      if prior.recorded > v.recorded then continue
      if prior.recorded == v.recorded then
        tied := true
        continue
    winner := some v
    tied := false
  let some v := winner | throw .missing
  if tied then throw .ambiguous
  return v.snapshot

/-- Use this temporal row as named parameters for a catalog query. Preserve
all matches. A gap in history differs from a valid query with no matches. -/
def Row.queryAt {db : Catalog} (row : Row params) (plan : Catalog.Plan db params result)
    (history : List (Version db)) : Except LookupError (List (Record result)) := do
  let snapshot ← row.origin.time.snapshotAt history
  (plan.eval snapshot row.origin.partition row.value).mapError LookupError.query

/-- Identify one original observation, independent of its time or content. -/
structure Identity where
  /-- Exact catalog revision. -/
  scope : IR.Ref
  /-- Authority partition. -/
  partition : String
  /-- Exact change or publication contract, including the namespace. -/
  stream : InteractionGraph.Node
  /-- Selected publisher for an event. -/
  producer : Option IR.Ref
  /-- Immutable source token. -/
  occurrence : String
  deriving BEq, Lean.ToJson

/-- Scoped logical key, separate from the physical position and timestamps. -/
def Occurrence.identity (p : Occurrence) : Identity :=
  ⟨p.scope, p.partition, .stream p.stream, p.stream.publisher?, p.occurrence⟩

/-- Equal IDs with changed time or source fields are conflicting evidence. -/
def Occurrence.sameReplay (a b : Occurrence) : Bool :=
  a.identity == b.identity && a.time == b.time && a.stream == b.stream &&
  if h : b.stream.fields = a.stream.fields then
    IR.sameRecord a.stream.fields a.payload (h ▸ b.payload)
  else false

/-- Failure to establish a complete, internally consistent temporal input. -/
inductive Error where
  /-- Foreign application or authority partition. -/
  | foreignScope
  /-- Stale source or changed layout. -/
  | contract
  /-- No stable logical identity. -/
  | missingOccurrence
  /-- An identity was reused with altered evidence. -/
  | conflict (identity : Identity)
  deriving BEq, Lean.ToJson

end Cohesive.Temporal

namespace Cohesive.Portable
open Storage Temporal

/-- A composable, cardinality-preserving or filtering fragment of the
relational language. A destination can issue at most one invocation per
source occurrence. Ordinary snapshot queries can still join the result. -/
structure StreamRelation where
  private mk ::
  /-- Underlying revisioned publication or change feed. -/
  source : Stream
  /-- Typed producer retained for semantic linking of published events. -/
  publisher : Option Handler
  /-- Output contract after all projections. -/
  result : Shape
  /-- Fused source-independent computation, shared with snapshot queries. -/
  transform : Transform source.fields result
  /-- Name of this whole transformation, if bound as an independent operator.
  Further fusion produces a different body and therefore drops this name. -/
  operator? : Option IR.Ref

namespace StreamRelation

/-- Read the original stream with no projection loss. -/
def scan (s : Stream) : StreamRelation :=
  ⟨s, none, s.fields, .identity _, none⟩

/-- Scan one exact publisher and require event membership during elaboration. -/
def events {root : Entity s} {cmd : Schema} {result : EnumSchema} {es : List EventContract}
    (event : EventContract) (producer : Transition root cmd result (.named es))
    (_ : event ∈ es := by decide) : StreamRelation :=
  ⟨.published event (some ⟨producer.id, producer.revision⟩), some (.mutation (.command producer)),
    event.fields, .identity _, none⟩

end StreamRelation

/-- Bind a named operator to a change stream. A publication used by a
durable flow also needs its producing command, supplied by `events`. -/
def InteractionGraph.Computation.Definition.scan (s : Stream)
    (c : InteractionGraph.Computation.Definition s.fields out) : StreamRelation :=
  { StreamRelation.scan s with result := out, transform := c.body, operator? := some c.target }

/-- Bind an independently executable operator directly to a typed publication.
Only the stream carries the publisher identity and temporal coordinates. -/
def InteractionGraph.Computation.Definition.events {root : Entity s} {cmd : Schema}
    {result : EnumSchema} {es : List EventContract}
    (e : EventContract) (c : InteractionGraph.Computation.Definition e.fields out)
    (producer : Transition root cmd result (.named es))
    (h : e ∈ es := by decide) : StreamRelation :=
  { StreamRelation.events e producer h with result := out, transform := c.body, operator? := some c.target }

namespace StreamRelation

/-- Attach a reusable transformation without changing the original publisher,
identity or temporal coordinates of surviving rows. -/
def through (r : StreamRelation) (stage : Transform r.result out) : StreamRelation :=
  ⟨r.source, r.publisher, out, r.transform.compose stage, none⟩

/-- Inline relational syntax and named stages use one composition rule. -/
def select (r : StreamRelation) (keep : Expr r.result .nil flag)
    (columns : Mapping r.result out) : StreamRelation :=
  r.through ⟨keep, columns⟩

/-- The ordinary positive query over a snapshot of source payloads. -/
def query (r : StreamRelation) : Query r.source.fields r.result :=
  r.transform.over .scan

-- Rooted keys and child owners are required direct text columns. Reject
-- invalid evidence before any temporal filter or projection can discard it.
private def hasIdentity (field : String) : (row : Shape) → Record row → Bool
  | .nil, _ => false
  | .field name (.scalar .text) rest, (value, tail) =>
    if name == field then !value.isEmpty else hasIdentity field rest tail
  | .field _ _ rest, (_, tail) => hasIdentity field rest tail

private def validImages : (s : Stream) → Record s.fields → Bool
  | .changes c, (before, after, _) =>
    let valid := fun row => hasIdentity c.key c.row row && c.owner?.all (hasIdentity · c.row row)
    (before.isSome || after.isSome) && before.all valid && after.all valid
  | _, _ => true

/-- Preserve both scope and exact producer while selecting from a mixed
input. Unrelated facts are ignored, matching names with stale revisions fail. -/
def input (r : StreamRelation) (scope : IR.Ref) (partition : String) (p : Occurrence) :
    Except Temporal.Error (Option (Record r.source.fields)) := do
  unless p.scope == scope && p.partition == partition do throw .foreignScope
  match r.source, p.stream with
  | .published e owner, .published actual (some producer) =>
    if e.id != actual.id || owner.any (·.id != producer.id) then return none
    unless e == actual && owner.all (· == producer) do throw .contract
  | .published .., .published _ none => throw .contract
  | .changes c, .changes actual =>
    if c.target.id != actual.target.id then return none
    unless c == actual do throw .contract
  | .updates u, .updates actual =>
    if u.target.id != actual.target.id then return none
    unless u == actual do throw .contract
  | _, _ => return none
  if p.occurrence.trimAscii.isEmpty || p.occurrence.contains '\x00' then throw .missingOccurrence
  if h : p.stream.fields = r.source.fields then
    let payload : Record r.source.fields := h ▸ p.payload
    unless validImages r.source payload do throw .contract
    return some payload
  else throw .contract

private def evaluate (r : StreamRelation) (p : Occurrence) (x : Record r.source.fields) :
    Option (Row r.result) :=
  (r.transform.apply x).map (fun row => ⟨p, row⟩)

/-- Erasing the time and provenance of a selected row agrees with ordinary
relational evaluation on the same singleton input. -/
theorem singleton_eq_query (r : StreamRelation) (p : Occurrence) (x : Record r.source.fields) :
    ((r.evaluate p x).toList.map Row.value) = r.query.eval [x] := by
  cases h : r.transform.predicate.eval x () <;>
    simp [evaluate, query, Transform.apply, Transform.over, Mapping.apply, Query.eval, Query.evalWith, h]

/-- Evaluate one occurrence against exactly the same relational predicate
and projection used for a snapshot. -/
def observe (r : StreamRelation) (scope : IR.Ref) (partition : String) (p : Occurrence) :
    Except Temporal.Error (Option (Row r.result)) := do
  let some x ← r.input scope partition p | return none
  return r.evaluate p x

/-- Reference bag semantics in supplied source order. A repeated ID must
agree even on fields removed by the filter or projection. Equal rows from
different occurrences remain distinct. -/
def during (r : StreamRelation) (scope : IR.Ref) (partition : String)
    (window : Window) (facts : List Occurrence) : Except Temporal.Error (Array (Row r.result)) := do
  let mut seen : Std.HashMap (Option (String × Nat) × String) Occurrence := {}
  let mut rows := #[]
  for p in facts do
    let some x ← r.input scope partition p | continue
    -- input fixed the stream, application and partition. An unfiltered
    -- event scan can still have several exact publishers.
    let key := (p.stream.publisher?.map fun ref => (ref.id, ref.revision), p.occurrence)
    if let some prev := seen[key]? then
      unless prev.sameReplay p do throw (.conflict p.identity)
    else
      seen := seen.insert key p
      if window.contains p.time then
        if let some row := r.evaluate p x then rows := rows.push row
  return rows

end StreamRelation
end Cohesive.Portable

namespace Cohesive.Storage

/-- Attach a reusable stage directly to a change feed or an all-publisher scan.
Event flows still require an exact source via StreamRelation.events. -/
def Stream.through (s : Stream) (stage : Transform s.fields out) : Portable.StreamRelation :=
  (Portable.StreamRelation.scan s).through stage

/-- A raw change or publication stream can appear directly in a relation.
For event destinations use StreamRelation.events to retain the typed producer. -/
def Stream.select (s : Stream) (keep : Expr s.fields .nil flag) (columns : Mapping s.fields out) :
    Portable.StreamRelation :=
  s.through ⟨keep, columns⟩

end Cohesive.Storage
