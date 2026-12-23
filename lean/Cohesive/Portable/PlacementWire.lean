import Cohesive.Relations.Pagination
import Cohesive.Portable.DiagnosticWire

/-!
# Query deployment and physical evidence

A deployment is a trusted claim about available storage. A manifest describes
one decision for a pinned logical query. Only the planner can make that
decision executable. The v4 JSON profile uses inline tags for adapter profiles,
logical demands and physical stages.
-/
namespace Cohesive.Portable.Wire.Placement
open Lean (Json ToJson FromJson toJson fromJson?)

/-- Domain separator included in every physical fingerprint. -/
def version := "catalog-placement-v4"

/-- Counts and zero-based stage positions must fit the target address space. -/
abbrev Size := Nat

/-- Caps enforced together when composing independent observations. -/
structure Limits where
  /-- Total transferred row occurrences. -/
  rows : Size
  /-- Total encoded transfer bytes. -/
  bytes : Size
  /-- Distinct keys per reader call. -/
  batchSize : Size
  /-- Driver and reader calls combined. -/
  roundTrips : Size
  /-- Maximum number of matches per key. -/
  fanOut : Size
  /-- Maximum number of joined occurrences. -/
  outputRows : Size
  deriving ToJson, FromJson

/-- Permitted realizations in order of increasing deployment complexity. -/
inductive Policy where
  /-- Caller-owned snapshots only. -/
  | memory
  /-- A single native statement, without local residuals. -/
  | databaseOnly
  /-- Permit bounded local composition when a single statement cannot cover the tree. -/
  | boundedMixed : Limits → Policy
  deriving ToJson, FromJson

/-- Whether acquisition may span independent observations. -/
inductive Consistency where
  /-- All reads share a snapshot. -/
  | singleSnapshot
  /-- Each domain may supply a separate snapshot. -/
  | independent
  deriving ToJson, FromJson

/-- Evidence order is part of the v4 physical fingerprint. -/
inductive Guarantee where
  /-- Apply the authorized partition before returning rows. -/
  | partitionScope
  /-- Return every matching occurrence. -/
  | complete
  /-- Preserve duplicates and encounter order. -/
  | orderedBag
  /-- Use binary text comparisons. -/
  | binaryText
  /-- Preserve signed 64-bit values. -/
  | exactI64
  /-- Supply a single snapshot for the whole statement. -/
  | statementSnapshot
  deriving ToJson, FromJson

/-- Physical scalar representation checked by the selected dialect. -/
inductive Encoding where
  /-- Text or an enum wire value. -/
  | text
  /-- Signed integer. -/
  | int64
  /-- Native Boolean. -/
  | boolean
  /-- Integer restricted to 0 and 1. -/
  | zeroOne
  deriving ToJson, FromJson

/-- One logical field mapped to a physical column. -/
structure Column where
  /-- Logical field selector. -/
  field : String
  /-- Physical identifier before dialect quoting. -/
  column : String
  /-- Physical scalar representation. -/
  encoding : Encoding
  /-- Whether storage permits null. -/
  nullable : Bool
  deriving ToJson, FromJson

/-- Dedicated ordering and outer-join presence witness. -/
structure Ordinal where
  /-- Physical integer column. -/
  column : String
  /-- No repeated position within a partition. -/
  uniqueWithinPartition : Bool
  /-- A nullable witness cannot establish presence. -/
  nullable : Bool
  deriving ToJson, FromJson

/-- Deployment evidence for pushing ordered pages into a native statement.
All names are logical source fields. An index alone never proves uniqueness. -/
structure PageAccess where
  /-- Fields jointly unique within a partition. An empty list makes no uniqueness claim. -/
  uniqueWithinPartition : List String
  /-- Text fields constrained to ASCII, so binary order agrees with UTF-16 ordinal. -/
  asciiFields : List String
  /-- Actual ordered index prefixes with the adapter's binary text collation.
  Each tuple lists fields in physical order with their forward directions. -/
  orderedIndexes : List (List (String × Catalog.Direction))
  deriving ToJson, FromJson

/-- A candidate derived from the same physical keys that produce the statement.
The manifest records the query, deployment and source revision. -/
structure PageIndex where
  /-- Binding owning the proposed index. -/
  source : String
  /-- Logical equality prefix followed by ordering fields. -/
  keys : List (String × Catalog.Direction)
  /-- Quoted, dialect-specific index terms including physical column names. -/
  keySql : String
  /-- A declared index supplies the requested prefix and any required ordering. -/
  covered : Bool
  deriving ToJson, FromJson

/-- Indexes for acquiring inputs cannot establish the order of computed measures. -/
inductive PageInput where
  /-- Probe a scoped right table for each left occurrence. -/
  | joinLookup (index : PageIndex)
  /-- Restrict the driving scan and cluster the contributing rows by group key. -/
  | groupInput (index : PageIndex)
  deriving ToJson, FromJson

/-- Native SQL mapping. Absence of the partition driver grant means denial. -/
structure Table where
  /-- SQL namespace. -/
  «namespace» : String
  /-- Canonicalized by field before fingerprinting. -/
  columns : List Column
  /-- Stable order and presence evidence. -/
  ordinal : Ordinal
  /-- Required on page drivers and on joins whose lookup must preserve cardinality. -/
  pageAccess? : Option PageAccess := none
  /-- Optional tighter bound on aggregate input occurrences. -/
  maxAggregateRows? : Option Size := none
  /-- Explicit permission for a partition-only driver. -/
  allowPartitionDriver? : Option Bool := none
  deriving ToJson, FromJson

/-- A scoped reader may support batches without speaking SQL. -/
structure Reader where
  /-- Maximum number of distinct keys per call. -/
  maxBatchKeys : Size
  /-- Maximum encoded key length. -/
  maxKeyBytes : Size
  deriving ToJson, FromJson

/-- Versioned binding profile and its specific evidence. -/
inductive Adapter where
  /-- PostgreSQL 16 ordered SQL. -/
  | postgres16OrderedV2 : Table → Adapter
  /-- SQLite ordered SQL. -/
  | sqliteOrderedV1 : Table → Adapter
  /-- Ordered key batches in one partition. -/
  | partitionBatchV2 : Reader → Adapter
  deriving ToJson, FromJson

-- Move a derived single-constructor object into the inline v4 layout.
-- Keep constructor names and payload fields in the inductive declaration.
private def inlineTag (key : String) (value : Json) : Json :=
  match value with
  | .obj o => match o.toList with
    | [(tag, body)] => body.setObjVal! key (.str tag)
    | _ => .null
  | _ => .null

private def unpack (key : String) (value : Json) : Except String Json := do
  let tag ← value.getObjValAs? String key
  return Json.mkObj [(tag, .obj ((← value.getObj?).erase key))]

/-- Selector for a versioned adapter. -/
def profileTag := "profile"

-- Use the derived codec for the payload before inlining the profile tag.
attribute [-instance] instToJsonAdapter instFromJsonAdapter
instance : ToJson Adapter := ⟨fun a => inlineTag profileTag (instToJsonAdapter.toJson a)⟩
instance : FromJson Adapter := ⟨fun j => unpack profileTag j >>= instFromJsonAdapter.fromJson?⟩

/-- Source claims established by deployment, independently of the query. -/
structure Binding where
  /-- Entity identity. -/
  id : String
  /-- Digest of the entity and its enum definitions. -/
  schema : String
  /-- Shared execution and snapshot boundary. -/
  domain : String
  /-- Storage relation. -/
  relation : String
  /-- Reader or SQL mapping. -/
  adapter : Adapter
  /-- Set of index prefixes. Field order within each prefix is significant. -/
  indexes : List (List String)
  /-- Capabilities asserted for this source. -/
  guarantees : List Guarantee
  /-- Explicit field grants for residual evaluation. Omission grants nothing. -/
  transfer? : Option (List String) := none
  deriving ToJson, FromJson

/-- Configuration supplied to the planner before any rows are acquired. -/
structure Deployment where
  /-- Allowed placement strategies. -/
  policy : Policy
  /-- Required snapshot boundary. -/
  consistency : Consistency
  /-- At most one binding per source identity. -/
  bindings : List Binding
  deriving ToJson, FromJson

/-- Statement placeholders never carry invocation values. -/
inductive Parameter where
  /-- Trusted host scope. -/
  | partition
  /-- Named application argument. -/
  | argument : String → Parameter
  deriving ToJson, FromJson

/-- Operations advertised by the selected adapter. -/
inductive Method where
  /-- Keyed access within the authorized partition. -/
  | scopedLookup
  /-- Join preserving left occurrences. -/
  | orderedLeftJoin
  /-- Measures on a scoped input. -/
  | scopedAggregate
  /-- Measures over joined inputs. -/
  | aggregateJoin
  /-- Measures evaluated per outer occurrence. -/
  | correlatedAggregate
  /-- Scoped, ordered windows with an optional exclusive continuation. -/
  | orderedPage
  /-- Multiple ordered key lookups in one partition. -/
  | partitionBatch
  deriving ToJson, FromJson

/-- Expression or measure semantics demanded by a logical operator. -/
inductive Feature where
  /-- Scalar or enum literal. -/
  | literal
  /-- Nested field path. -/
  | nestedField
  /-- Primary input field. -/
  | firstBinding
  /-- Secondary input field. -/
  | secondBinding
  /-- Scalar equality. -/
  | scalarEquality
  /-- Signed comparison. -/
  | integerOrder
  /-- Left-to-right conjunction. -/
  | shortCircuitAnd
  /-- Checked integer scaling. -/
  | checkedScale
  /-- Checked integer addition. -/
  | checkedAdd
  /-- Checked integer subtraction. -/
  | checkedSubtract
  /-- Evaluate only the selected branch. -/
  | lazyChoice
  /-- Grouping key. -/
  | groupKey
  /-- Count occurrences. -/
  | count
  /-- Count distinct values. -/
  | countDistinct
  /-- Exact sum with signed result check. -/
  | exactSumI64
  /-- Exact mean rounded down. -/
  | exactAvgFloorI64
  /-- Minimum with empty-input failure. -/
  | minOrError
  /-- Maximum with empty-input failure. -/
  | maxOrError
  /-- Existential reduction. -/
  | any
  /-- Universal reduction. -/
  | all
  /-- Predicate scoped to a measure. -/
  | filteredMeasure
  deriving ToJson, FromJson

/-- Alternative rejected during planning. -/
inductive Candidate where
  /-- Single statement. -/
  | database
  /-- Overall deployment. -/
  | deployment
  deriving ToJson, FromJson

/-- Exact aggregate arithmetic implementation. -/
inductive Accumulator where
  /-- PostgreSQL arbitrary precision decimal. -/
  | numeric
  /-- SQLite signed 32-bit limbs. -/
  | signedLimbs32
  deriving ToJson, FromJson

/-- Identity used to separate correlated invocations. -/
inductive Correlation where
  /-- Retain each outer occurrence, including repeated keys. -/
  | parentOccurrence
  deriving ToJson, FromJson

/-- Result protocol for a pushed aggregate. -/
inductive ResultEncoding where
  /-- One complete result or one query failure. -/
  | queryResult
  deriving ToJson, FromJson

/-- Evidence for exact, bounded SQL aggregation. -/
structure AggregateContract where
  /-- Input probe threshold. -/
  maxInputRows : Size
  /-- Logical paths with probes. -/
  boundedInputs : List String
  /-- Correlation strategy, null for an uncorrelated plan. -/
  correlation : Option Correlation
  /-- Dialect-specific exact arithmetic strategy. -/
  accumulator : Accumulator
  /-- Result encoding profile. -/
  result : ResultEncoding
  deriving ToJson, FromJson

/-- A parameterized statement and optional aggregate evidence. -/
structure Statement where
  /-- Rendered SQL with placeholders. -/
  statement : String
  /-- Slots in first-use order. -/
  parameters : List Parameter
  /-- Present only for an aggregate plan. -/
  aggregate? : Option AggregateContract := none
  deriving ToJson, FromJson

/-- One operation in evaluation order. -/
inductive Action where
  /-- Evaluate the admitted logical tree on snapshots. -/
  | evaluate (workLimit : Size)
  /-- Run a statement in one execution domain. -/
  | statement : Statement → Action
  /-- Transfer only the named fields. -/
  | transfer (fields : List String)
  /-- Deduplicate reader keys while retaining driver occurrences. -/
  | distinctKeys (field : String)
  /-- Read ordered matches for a bounded set of keys. -/
  | partitionBatch (key : String) (batchSize maxKeyBytes : Size) (fields : List String)
  /-- Restore driver order and unmatched rows under the residual budget. -/
  | orderedLeftJoin (limits : Limits) (workLimit : Size)
  deriving ToJson, FromJson

/-- Selector for a physical stage. -/
def operationTag := "operation"

/-- A stage covers the subtree rooted at its logical occurrence. -/
structure Stage where
  /-- Logical occurrence path. -/
  node : String
  /-- Execution domain or local memory. -/
  location : String
  /-- Physical work, including auxiliary transfer steps. -/
  action : Action

instance : ToJson Stage := ⟨fun s => (inlineTag operationTag (toJson s.action)).mergeObj
  (Json.mkObj [("node", .str s.node), ("location", .str s.location)])⟩
instance : FromJson Stage := ⟨fun j => do
  return ⟨← j.getObjValAs? _ "node", ← j.getObjValAs? _ "location", ← fromJson? (← unpack operationTag j)⟩⟩

/-- Classification for the whole query or a single logical occurrence. -/
inductive Decision where
  /-- Direct evaluation. -/
  | native
  /-- Execution conditional on binding evidence. -/
  | constrained
  /-- Multiple facilities implement the operation together. -/
  | composed
  /-- No permitted realization. -/
  | unavailable
  deriving ToJson, FromJson

/-- Physical execution boundary. -/
inductive Location where
  /-- Caller-owned snapshots. -/
  | memory
  /-- Single SQL statement. -/
  | database
  /-- Bounded local combination of remote results. -/
  | mixed
  /-- Rejected deployment. -/
  | unavailable
  deriving ToJson, FromJson

/-- Logical demand at one occurrence. Scan evidence identifies the exact source. -/
inductive Demand where
  /-- Read one source in the supplied partition. -/
  | scan (id : String) (revision : Nat) (schema partition : String)
  /-- Row predicate. -/
  | filter («requires» : List Feature)
  /-- Projected expressions. -/
  | project («requires» : List Feature)
  /-- Ordered sum or full partition total. -/
  | windowSum (ordered : Bool)
  /-- Pair projection with optional fallback. -/
  | projectedJoin (fallback : Bool) («requires» : List Feature)
  /-- Unique ordered window. A boundary seeks strictly past the given tuple. -/
  | orderedPage (limit offset : Nat) (keyset : Bool)
  /-- Global measures. -/
  | globalAggregate («requires» : List Feature)
  /-- Groups in first occurrence order. -/
  | groupByFirstOccurrence («requires» : List Feature)
  /-- Preserve unmatched left occurrences. -/
  | orderedLeftJoin («requires» : List Feature)
  /-- Exactly one correlated result. -/
  | scalarOrCardinalityError («requires» : List Feature)
  /-- Collect correlated occurrences. -/
  | collect («requires» : List Feature)
  /-- Existence of a correlated occurrence. -/
  | «exists» («requires» : List Feature)
  deriving ToJson, FromJson

/-- Selector for a logical operator. -/
def operatorTag := "op"

/-- Provenance from a logical occurrence to its covering physical stage. -/
structure Requirement where
  /-- Logical occurrence path. -/
  node : String
  /-- Operator and demanded expression features. -/
  demand : Demand
  /-- Classification under the selected policy. -/
  decision : Decision
  /-- Zero-based index, absent when unavailable. -/
  stage? : Option Size

instance : ToJson Requirement := ⟨fun r =>
  let j := (inlineTag operatorTag (toJson r.demand)).mergeObj
    (Json.mkObj [("node", .str r.node), ("decision", toJson r.decision)])
  match r.stage? with | none => j | some i => j.setObjVal! "stage" (toJson i)⟩
instance : FromJson Requirement := ⟨fun j => do
  return ⟨← j.getObjValAs? _ "node", ← fromJson? (← unpack operatorTag j),
    ← j.getObjValAs? _ "decision", ← j.getObjValAs? _ "stage"⟩⟩

/-- Rejection categories supported by the v4 placement profile. The
candidate, logical occurrence and explanation are recorded separately. -/
inductive RejectionCode where
  /-- Aggregate inputs require a common execution domain. -/
  | aggregateAffinity
  /-- Unsupported expression under an aggregate. -/
  | aggregateExpression
  /-- The adapter cannot prove the requested aggregate work bound. -/
  | aggregateLimit
  /-- Unsupported binding scope in an aggregate. -/
  | aggregateScope
  /-- Unsupported aggregate projection. -/
  | aggregateSelector
  /-- The adapter cannot compile the requested aggregate. -/
  | aggregateUnavailable
  /-- The lookup cannot lower a grouped input. -/
  | aggregation
  /-- No certified lowering preserves the requested ordering and uniqueness. -/
  | pagination
  /-- The reader cannot perform the bounded batch. -/
  | batchUnavailable
  /-- The binding has no execution domain or relation. -/
  | binding
  /-- The correlated child cannot produce this projection. -/
  | childProjection
  /-- Two logical fields map to the same physical column. -/
  | columnCollision
  /-- The supplied column contract is incompatible. -/
  | columnContract
  /-- The recipe cannot preserve the requested consistency. -/
  | consistency
  /-- Unsupported correlation shape. -/
  | correlation
  /-- The join spans incompatible statement targets. -/
  | crossSourceJoin
  /-- A lookup needs a direct scan. -/
  | derivedInput
  /-- The reader and driver domains do not support this split. -/
  | domain
  /-- The binding lacks a required guarantee. -/
  | guarantee
  /-- A physical identifier cannot be represented safely. -/
  | identifier
  /-- Lookup keys must be text. -/
  | keyType
  /-- The requested limits cannot be honored. -/
  | limits
  /-- A demanded field has no column mapping. -/
  | missingColumn
  /-- No native statement compiler is available. -/
  | nativeUnavailable
  /-- The dialect cannot construct an object of this width. -/
  | objectWidth
  /-- The supplied ordering evidence is insufficient. -/
  | orderEvidence
  /-- A partition-only scan requires explicit permission. -/
  | partitionDriver
  /-- The requested policy forbids the recipe. -/
  | policy
  /-- The predicate cannot be lowered to a lookup. -/
  | predicate
  /-- The projection cannot be lowered to this placement. -/
  | projection
  /-- Batch reader limits are incompatible. -/
  | readerLimits
  /-- The dialect cannot represent the output label. -/
  | resultLabel
  /-- The binding pins a different schema. -/
  | schemaMismatch
  /-- The required ordered lookup prefix is absent. -/
  | scopedIndex
  /-- The requested split requires a join. -/
  | split
  /-- Unsupported operator topology. -/
  | topology
  /-- A demanded field cannot cross the boundary. -/
  | transferDenied
  /-- No deployment binding for a demanded source. -/
  | unboundSource
  deriving ToJson, FromJson

/-- An alternative that failed admission, even when another succeeded. -/
structure Rejection where
  /-- Strategy under consideration. -/
  candidate : Candidate
  /-- Machine-readable diagnostic. -/
  code : RejectionCode
  /-- Affected logical occurrence. -/
  node : String
  /-- Human-readable explanation. -/
  reason : String
  deriving ToJson, FromJson

/-- Ordered map keyed by an exact source or query identity. -/
abbrev ById (α : Type) := Std.TreeMap String α

/-- Independently approved physical fingerprints by query ID. A durable
journal retains the same approvals across restart and compaction. -/
abbrev QueryPins := ById String

/-- Reviewable evidence for one query. The host always replans before execution. -/
structure Manifest where
  /-- Planner domain separator. -/
  planner : String
  /-- Exact operation identity. -/
  query : IR.Ref
  /-- Declaration location. -/
  source : String
  /-- Logical artifact digest. -/
  logical : String
  /-- Permitted placement strategies. -/
  policy : Policy
  /-- Snapshot requirement. -/
  consistency : Consistency
  /-- Advertised methods by source. -/
  methods : ById (List Method)
  /-- Normalized evidence by source. -/
  bindings : ById Binding
  /-- Postorder logical occurrences. -/
  requirements : List Requirement
  /-- Overall execution boundary. -/
  location : Location
  /-- Overall realization. -/
  decision : Decision
  /-- Evaluation order. -/
  stages : List Stage
  /-- Ordered index advice for a directly mapped page, including a missing access path. -/
  pageIndex? : Option PageIndex := none
  /-- Supporting access paths keyed by scan occurrence, independent of final order. -/
  pageInputs? : Option (ById PageInput) := none
  /-- Reasons for unavailable alternatives. -/
  rejected : List Rejection
  /-- SHA-256 over the canonical object excluding this field. -/
  physical : String
  deriving ToJson, FromJson

end Cohesive.Portable.Wire.Placement
