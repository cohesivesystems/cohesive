import Cohesive.Relations.Keyed
import Cohesive.Syntax.View
import Cohesive.Protocol.Reaction
import Cohesive.Publication
import Cohesive.Backfill
import Cohesive.Assurance
import Cohesive.Syntax.DataImport
import Cohesive.Portable.RelationalFlow
import Cohesive.ChannelExecution

/-!
# Deploy a verified application

Keep deployment policy out of the application. This first construction runs
optimistic or individually serialized entity commands and serial workflow replay with a PostgreSQL coordinator.
A host-local queue can lose admissions. The PostgreSQL journal retains them and drives recovery.
-/
namespace Cohesive.Infra
open Portable

/-- Changes to the executable deployment contract require a new profile. -/
def deploymentProfile := "postgres-serial/15"

/-- A scaled catalog read needs a host that verifies the second column. -/
def scaledDeploymentProfile := "postgres-serial/15+scaled-read/1"

/-- Scheduled subscriptions require a reader with the atomic scope journal. -/
def eventScopeExtension := "+event-scope/1"

/-- Bound the number of ordered inputs expanded for one physical address. -/
def partitionLimit : Nat := 8

/-- Maximum retained polling identities per host, including completed operations. -/
def admissionLimit : Nat := 100000

/-- Bound the sessions and workers reserved by one keyed coordinator. -/
def keyedPublicationLimit : Nat := 32

/-- Commit acknowledgment requested from each PostgreSQL session. -/
inductive Durability where
  /-- Require local WAL flush before acknowledging a commit. -/
  | synchronous
  /-- Acknowledged steps may disappear after a database crash. -/
  | asynchronous
  deriving BEq, Lean.ToJson

/-- The same isolation vocabulary names session defaults and individual demands. -/
abbrev Isolation := IR.Isolation

/-- Operator-owned database requirements. Credentials remain runtime inputs. -/
structure Postgres where
  /-- Logical name of the coordinator connection. -/
  connection : String
  /-- Exact server major version. -/
  version : Nat
  /-- Required acknowledgment mode. -/
  durability : Durability := .synchronous
  /-- Expected session default for application transactions. -/
  isolation : IR.Isolation := .readCommitted
  deriving BEq, Lean.ToJson

/-- A versioned deployment owns its named resources. This host needs one coordinator. -/
inductive Resource where
  /-- Coordinator and default storage authority. -/
  | postgres : Postgres → Resource
  /-- Independent PostgreSQL database consuming an asynchronous change feed. -/
  | projection : Postgres → Resource
  /-- An independently hosted root with conditional items. -/
  | cosmos : Realization.Cosmos → Resource
  deriving Lean.ToJson

/-- Logical connection used to resolve both host bindings and entity placements. -/
def Resource.name : Resource → String
  | .postgres p | .projection p => p.connection
  | .cosmos c => c.offer.connection

/-- An exact entity-to-resource decision. A missing placement uses the coordinator. -/
structure Placement where
  /-- Entity identity and revision. -/
  subject : IR.Ref
  /-- Logical name within this deployment. -/
  resource : String
  /-- Ordered physical key, derived from the scoped logical address. -/
  components : List Storage.Component
  /-- Queries accepting independent observations from this authority. -/
  independent : List IR.Ref
  /-- Required equality indexes. Omit for the original unindexed profile. -/
  indexes? : Option (List String) := none
  deriving Lean.ToJson

/-- Place an entity using its logical scope by default. Partition and index
selectors are checked against its schema. For materializations use the
`store result resource { table := ... }` form below. -/
def store (entity : Entity s) (resource : Resource)
    (partitionBy : Storage.Partition s.shape := .field entity.partition)
    (independent : List IR.Ref := []) (indexes : List (Path s.shape text) := []) : Storage.Binding :=
  { entity, resource := resource.name, partitionBy, independent, indexes }

/-- Place a materialization on a named authority. Unmapped labels are preserved. -/
def ViewStore.bind (m : Storage.Materialization) (resource : Resource) (table : String)
    (columns : List (String × String)) (source : String) : ViewStore :=
  ⟨m, resource.name, table, columns, source⟩

/-- Resolve an override against the result shape, including renamed fields. -/
def ViewStore.column (m : Storage.Materialization) (p : Path m.projection.result k) (name : String) :
    String × String := (p.directName.getD "", name)

private def storeKeyword := Lean.Parser.nonReservedSymbol "store" (includeIdent := true)

/-- Place a materialization on a named resource with a required table and
optional column overrides checked against the query result. Only claim the
table form so ordinary entity applications keep their named arguments. -/
scoped syntax:lead atomic(storeKeyword term:max term:max "{" &"table") ":=" str
    (&"columns" ":=" "{" (ident ":=" str),* "}")? "}" : term
open scoped Cohesive.ExpressionSyntax in
macro_rules
  | `(store $m:term $resource:term { table := $table:str }) =>
    `(ViewStore.bind $m $resource $table [] location%)
  | `(store $m:term $resource:term { table := $table:str columns := { $[$names:ident := $values:str],* } }) => do
    Schema.checkFieldNames names
    let fields ← (names.zip values).mapM fun (name, value) =>
      `(ViewStore.column $m (path% $name) $value)
    `(ViewStore.bind $m $resource $table [$[$fields],*] location%)

/-- Execution protocol for writers of a single entity. -/
inductive EntityExecution where
  /-- Evaluate concurrently, fence publication on the subject version. -/
  | optimistic
  /-- Enable PostgreSQL transaction locks for roots that request serialized commands. -/
  | keyedTransactions
  /-- Require non-overlapping turns, including during handoff. -/
  | exclusiveTurns
  deriving BEq, Lean.ToJson

/-- Physical admission and scheduling for this deployment's serial workflows. -/
inductive ProcessExecution where
  /-- The queue and polling identities live in the serving host. Entity receipts are separate. -/
  | hostLocal
  /-- Journal admissions, progress and results on the named coordinator. One dispatcher
  discovers pending work on startup and continues the original attempt. -/
  | postgresJournal : String → ProcessExecution
  /-- PostgreSQL tracks each pending command before dispatch. Independent stores
  must commit the decision and its exact occurrence receipt together. One active
  dispatcher, stable placement and retained receipts are required across restarts. -/
  | postgresReceiptJournal : String → ProcessExecution
  deriving BEq, Lean.ToJson

/-- Reference a provisioned coordinator by its logical connection. The resource
declaration remains the sole source of its version and commit policy. -/
def ProcessExecution.postgres (database : Postgres) : ProcessExecution :=
  .postgresJournal database.connection

/-- Continue the same serial attempt across independent receipt authorities.
This does not provide a shared transaction or concurrent worker takeover. -/
def ProcessExecution.postgresWithReceipts (database : Postgres) : ProcessExecution :=
  .postgresReceiptJournal database.connection

/-- Acceptance is scoped to loss of queued work and polling identities on
host restart. It grants no waiver for storage, execution or delivery. -/
structure AcceptAdmissionLoss where
  /-- Accountable operator or team. -/
  owner : String
  /-- Why this deployment can tolerate outstanding requests disappearing. -/
  reason : String
  deriving Lean.ToJson

/-- Bound on distinct identities retained by the selected process interpreter. -/
structure Admission where
  /-- Count completed requests too, so retries keep their identity. -/
  capacity : Nat
  /-- Required for host-local admission and forbidden for automatic recovery. -/
  acceptLoss? : Option AcceptAdmissionLoss := none
  deriving Lean.ToJson

/-- Read a nullable precise column, scaling the original whole value until converted.
The table owner remains responsible for synchronizing both writers. -/
structure ScaledRead where
  /-- Integer field backed by the original whole-unit column. -/
  field : String
  /-- Nullable physical column containing the converted quantity, when known. -/
  precise : String
  /-- Positive number of precise units per original unit. -/
  factor : Nat
  deriving Lean.ToJson

/-- An externally owned PostgreSQL table in public, dedicated to this scope.
The adapter derives the synthetic identity from the ordered text key. -/
structure ReadTable where
  /-- Exact catalog source contract, separate from mutable roots. -/
  subject : IR.Ref
  /-- Physical table name. Non-selector fields use the same column names. -/
  table : String
  /-- Nonempty unique tuple of direct text columns, also the source order. -/
  keys : List String
  /-- Optional precise read with checked fallback to the original column. -/
  scaled? : Option ScaledRead := none
  /-- Explicit replacement grant for one logical integer column. -/
  writable? : Option String := none
  deriving Lean.ToJson

/-- Bind a catalog source on the coordinator. Read-only unless an exact field is granted. Neither selector
is stored in the source table. Both are supplied by the adapter. -/
def readTable (entity : Entity s) (table : String) (keys : List (Path s.shape text))
    (writable? : Option (Path s.shape integer) := none) : ReadTable :=
  ⟨⟨entity.id, entity.revision⟩, table, keys.map (fun k => k.directName.getD ""), none,
    writable?.map (fun k => k.directName.getD "")⟩

/-- One typed integral read during an online change of scale. A replacement
of this field writes the precise column and leaves rounding to the migration. -/
def readScaled (entity : Entity s) (table : String) (keys : List (Path s.shape text))
    (field : Path s.shape integer) (precise : String) (factor : Nat)
    (writable? : Option (Path s.shape integer) := none) : ReadTable :=
  { readTable entity table keys writable? with scaled? := some ⟨field.directName.getD "", precise, factor⟩ }

/-- Physical whole-result publication. The source enumerates keys. Serving the
stored result through a compatible HTTP view is an independent opt-in. -/
structure PagePublication (K : Type := KeyedMaterialization) where
  /-- Optional reader. Legacy publications use this route as the definition too. -/
  endpoint? : Option String
  /-- One logical computation. Omitted only in legacy route-defined deployments. -/
  computation? : Option K
  /-- Exact source contract enumerating the input keys. -/
  subject : IR.Ref
  /-- Document key label. Also the stored column for a single text binding. -/
  column : String
  /-- Parameter to stored column, in query parameter order after linking. -/
  keyFields? : Option (List (String × String)) := none
  /-- Label for the result array in the published document. -/
  items : String
  /-- Operator-supplied Elasticsearch loopback resource name. -/
  connection : String
  /-- Exclusively owned read alias. -/
  alias : String
  /-- Optional operator start and status route. A headless worker starts explicitly. -/
  control? : Option String
  /-- Maximum number of distinct keys ever enrolled, including retired keys. -/
  maxKeys : Nat
  deriving Lean.ToJson

/-- Tie key enumeration to a declared entity and a typed scalar selector. -/
def publishPages (endpoint : String) (entity : Entity s) (key : Path s.shape text)
    (connection alias control : String) (items := "items") (maxKeys := 64) : PagePublication :=
  ⟨some endpoint, none, ⟨entity.id, entity.revision⟩, key.directName.getD "", none, items,
    connection, alias, some control, maxKeys⟩

/-- Store a complete result per source key. The optional endpoint must project
the exact registered query with the same fields, ordering, prefix and budgets. -/
def publishKeyed (computation : KeyedMaterialization) (entity : Entity s) (key : Path s.shape text)
    (connection alias : String) (items := "items") (maxKeys := 64)
    (serve : Option String := none) (control : Option String := none) : PagePublication :=
  ⟨serve, some computation, ⟨entity.id, entity.revision⟩, key.directName.getD "", none, items,
    connection, alias, control, maxKeys⟩

/-- Enumerate typed query arguments from direct columns of a stored source.
The projection labels are parameter names. Declaration order is immaterial. -/
def publishBy (computation : KeyedMaterialization) (entity : Entity s)
    (key : RecordProjection s.shape) (connection alias : String)
    (items := "items") (maxKeys := 64) (control : Option String := none) : PagePublication :=
  let fields := key.fields.map fun f =>
    let path := IR.Selector.lower f.source
    (f.label, match path.steps, path.leaf with | [], [name] => name | _, _ => "")
  ⟨none, some computation, ⟨entity.id, entity.revision⟩, "key", some fields, items,
    connection, alias, control, maxKeys⟩

section
open Lean
private def publishKeyword := Parser.nonReservedSymbol "publishKeyed" (includeIdent := true)

/-- Record selectors project named query parameters. Even a one-field record
keeps its typed document key. A bare field keeps the existing text ID.
Forward the remaining arguments together so named overrides retain their defaults. -/
scoped syntax:lead atomic(publishKeyword term:max term:max "(" "fun" ident "=>" "{")
    viewEntry+ "}" ")" Parser.Term.argument+ : term

macro_rules
  | `(publishKeyed $m:term $entity:term (fun $row:ident => { $[$fields:viewEntry]* }) $args*) =>
    `(publishBy $m $entity (projection fun $row => { $[$fields:viewEntry]* }) $args*)

end

/-- An existing PostgreSQL subscriber already translates source events to
dirty page keys. Its trusted no-argument function enqueues work transactionally.
The application drains the queue and never rewrites the subscriber's receipts. -/
structure PageInbox where
  /-- Trusted invoker-rights function that claims index work. -/
  poll : String
  /-- Dedicated public queue of affected page keys. -/
  table : String
  /-- Single text primary key identifying a dirty page. -/
  key : String
  deriving Lean.ToJson

/-- Producer-owned append-only log. The positive bigint identity is stable
across delivery. The nullable JSONB images represent inserts, updates and deletes. -/
structure Outbox where
  /-- Public table retaining immutable occurrences. -/
  table : String
  /-- Stable occurrence ID column, independent of delivery order. -/
  identity : String
  /-- Image before the change, absent for an insertion. -/
  before : String
  /-- Image after the change, absent for a deletion. -/
  after : String
  deriving Lean.ToJson

/-- The exact catalog input whose local capture this binding replaces. -/
structure SourceBinding (α : Type) where
  /-- Exact entity and revision whose changes are covered. -/
  subject : IR.Ref
  /-- Adapter-specific contract for this binding only. -/
  config : α
  deriving Lean.ToJson

/-- Read updates from the producer's log for each matching stream subscription. -/
def postgres.outbox (entity : Entity s) (config : Outbox) : SourceBinding Outbox :=
  ⟨⟨entity.id, entity.revision⟩, config⟩

/-- Declare an inherited page subscriber. Apply it to a query input when
configuring incremental publication. No access to the producer log is required. -/
def postgres.inbox (config : PageInbox) ⦃s : Schema⦄ (entity : Entity s) : SourceBinding PageInbox :=
  ⟨⟨entity.id, entity.revision⟩, config⟩

/-- Retain one stream on the synchronous coordinator. Replay and pause
are independent of whether the application exposes any GETs. -/
structure StreamStore where
  /-- Consumer identity, source and maintenance requirement. -/
  view : Storage.StreamView
  /-- Optional prefix for this subscriber's pause, resume and replay routes. -/
  control? : Option String := none
  deriving Lean.ToJson

/-- Enable query-derived impact analysis, falling back to all enrolled keys
for unproven sources. Control exposure is optional. -/
structure IncrementalPages where
  /-- Per-input replacements for local page invalidation, independent of stream capture. -/
  inboxes? : Option (List (SourceBinding PageInbox)) := none
  /-- Optional prefix for the page worker's pause and resume routes. -/
  control? : Option String := none
  deriving Lean.ToJson

/-- One versioned composition. Source declarations retain typed storage bindings.
Only a checked deployment projects them into host placements. -/
structure Infrastructure (P : Type := Storage.Binding) (I : Type := Storage.Import) (B : Type := Backfill) (M : Type := ViewStore)
    (K : Type := KeyedMaterialization) where
  /-- Stable identity scoped by the operator. -/
  id : String
  /-- Positive exact revision of this composition. -/
  revision : Nat
  /-- Named storage resources, including exactly one PostgreSQL coordinator. -/
  resources : List Resource
  /-- At most one placement per declared root. -/
  placements : List P := []
  /-- Explicit read-only tables in the PostgreSQL coordinator database. -/
  readTables? : Option (List ReadTable) := none
  /-- Optional document write contract, independent of endpoint exposure. -/
  imports : List I := []
  /-- Optional controlled writer on the coordinator, independent of document imports. -/
  backfill? : Option B := none
  /-- Optional online cutover of one bounded collection view to Elasticsearch. -/
  pagePublication? : Option (PagePublication K) := none
  /-- Independently checkpointed publications, sorted by logical ID during lowering. -/
  keyedPublications? : Option (List (PagePublication K)) := none
  /-- At most one external capture authority per source. -/
  outboxes? : Option (List (SourceBinding Outbox)) := none
  /-- Independently replayable occurrence collections. -/
  streamStores? : Option (List StreamStore) := none
  /-- Optional selective refresh for the published query. -/
  incrementalPages? : Option IncrementalPages := none
  /-- One physical placement per maintained query. Routing is owned by APIs. -/
  materializations : List M := []
  /-- How entity writes are serialized. -/
  entities : EntityExecution
  /-- How workflow progress is recovered. -/
  processes : ProcessExecution
  /-- Queue retention and risk owner. -/
  admission : Admission
  deriving Lean.ToJson

private def hasEventScope (w : Workflow.Packed) : Bool :=
  match w with
  | .pack body => body.continuations.any (fun (_, b) => b matches .effect (.join {mode := .eventScope _, ..} _))

/-- Stable deployment diagnostics, distinct from the underlying receipt checks. -/
inductive Gap where
  /-- Supply a nonblank name and an exact positive revision. -/
  | invalidIdentity
  /-- Exactly one PostgreSQL coordinator is required. -/
  | invalidCoordinator
  /-- Choose a valid PostgreSQL major version. -/
  | invalidVersion
  /-- Serving sessions must default to read committed. -/
  | unsupportedIsolation
  /-- A transaction snapshot cannot precede the subject lock of a serialized command. -/
  | snapshotBeforeSubjectLock
  /-- Use a repository that records operation receipts. -/
  | receiptsRequired
  /-- The application requires synchronous acknowledgments. -/
  | durabilityConflict
  /-- Select a keyed transaction construction for a serialized root. -/
  | serializedCommandsUnavailable
  /-- Transaction locks cannot establish non-overlap across a failed session. -/
  | exclusiveTurnsUnavailable
  /-- Automatic recovery requires durable receipts, a compatible coordinator and no queue loss waiver. -/
  | schedulerUnavailable
  /-- A host-local queue cannot retain the named workflow's accepted requests. -/
  | workflowDurabilityUnavailable : IR.Ref → Gap
  /-- Host-local queues cannot arm and interrupt sibling subscriptions. -/
  | scopedHandlersUnavailable : IR.Ref → Gap
  /-- The serial interpreter cannot honor this workflow's attempt policy. -/
  | unsupportedAttemptPolicy : IR.Ref → Gap
  /-- The installed invocation table lacks the required journal columns. -/
  | recoveryStorageMismatch
  /-- Choose a positive lifetime bound within the host limit. -/
  | invalidCapacity
  /-- Explicitly accept the host-local queue boundary with owner and rationale. -/
  | admissionLossUnaccepted
  /-- The connected server has a different major version. -/
  | serverVersion
  /-- The session default differs from the admitted isolation level. -/
  | transactionIsolation
  /-- The session did not apply the selected commit policy. -/
  | commitMode
  deriving BEq, Lean.ToJson

/-- Operator policy for one subscriber worker. Changes affect scheduling,
never the identity or atomic scope of an individual delivery. -/
structure FlowExecution where
  /-- Maximum consecutive successful polls before yielding. Also bounds
  the inherited outbox read page. Each settlement keeps its own transaction. -/
  batchSize : Nat := 64
  /-- Delay after an empty poll, in milliseconds. -/
  idleMs : Nat := 100
  /-- First delay after an unsettled attempt, in milliseconds. -/
  retryMs : Nat := 100
  /-- Double consecutive retry delays up to this ceiling. Set equal to
  retryMs for a fixed delay. A successful poll resets the delay. -/
  maxRetryMs : Nat := 100
  deriving BEq, Lean.ToJson

/-- Upper bound on a single retained page and worker turn. -/
def flowBatchLimit : Nat := 1024

/-- Bound timer configuration to one minute per sleep. -/
def flowDelayLimit : Nat := 60000

/-- Execution policy cannot disable progress, spin or overflow the adapter. -/
def FlowExecution.valid (p : FlowExecution) : Bool :=
  0 < p.batchSize && p.batchSize <= flowBatchLimit &&
  0 < p.idleMs && p.idleMs <= flowDelayLimit &&
  0 < p.retryMs && p.retryMs <= p.maxRetryMs && p.maxRetryMs <= flowDelayLimit

/-- A placement and its independent worker policy. The composition owns only
semantic demands. The compiler derives capability evidence from the resource. -/
structure FlowBinding where
  /-- The original typed relational direction. -/
  flow : RelationalFlow
  /-- Resource selected to provide capture, dispatch and settlement. -/
  channel : Resource
  /-- Operator tuning for this subscriber. -/
  execution : FlowExecution := {}

/-- Assign a logical direction to a resource without modifying its graph. -/
def bindFlow (flow : RelationalFlow) (channel : Resource) (execution : FlowExecution := {}) :
    FlowBinding := ⟨flow, channel, execution⟩

/-- Add one optional integer to a public point GET. The lookup table is
dedicated to this deployment scope and keyed by the entity's local ID.
No lookup is performed for internal invocations of the same query. -/
inductive PointLookup where
  /-- Both selectors address direct fields of the same lookup row. -/
  | integerField {s : Schema} {root : Entity s} (endpoint : String) (query : IR.PointRead root)
      (table : String) (row : Shape) (key : Path row text) (field : Path row integer)
      (label : String) (minimum maximum : Int)

/-- Checked lookup binding. Absence omits the additional member. -/
structure LookupPlan where
  /-- Existing point GET. -/
  endpoint : String
  /-- Exact revision of its projection. -/
  query : IR.Ref
  /-- Scope-exclusive table in the coordinator's public schema. -/
  table : String
  /-- Text primary key. -/
  key : String
  /-- Non-null integer column. -/
  field : String
  /-- Additional response member. -/
  label : String
  /-- Inclusive lower bound on stored values. -/
  minimum : Int
  /-- Inclusive upper bound on stored values. -/
  maximum : Int
  deriving Lean.ToJson

private def PointLookup.lower (app : IR.Application.Definition) :
    PointLookup → Except String LookupPlan
  | .integerField name query table _ key field label lo hi => do
    let (q, _) ← query.definition.run {}
    unless app.entities.any (·.state.queries.contains q) && app.endpoints.any (fun
        | .http h => h.name == name && h.operation == .read q.target
        | _ => false) do
      throw s!"{name}: expected matching point GET for {query.id}"
    let some k := key.directName | throw s!"{name}: expected direct lookup key"
    let some f := field.directName | throw s!"{name}: expected direct lookup column"
    unless [table, k, f].all (fun n => !n.trimAscii.isEmpty && n.utf8ByteSize ≤ 63 &&
        !n.contains '\x00') && k != f && Get.validPartition label && !q.result.names.contains label &&
        -2147483648 ≤ lo && lo ≤ hi && hi ≤ 2147483647 do
      throw s!"{name}: invalid lookup table, field, label or int32 bounds"
    return ⟨name, q.target, table, k, f, label, lo, hi⟩

/-- A source-level binding. The application remains independently exportable. -/
structure Deployment where
  /-- Domain definitions and demands. -/
  application : Application
  /-- Facilities and boundary acceptance for this deployment only. -/
  infrastructure : Infrastructure
  /-- Operator bindings for private relational flows. -/
  flows : List FlowBinding := []
  /-- Optional application-owned conversation inbox. -/
  participant? : Option Protocol.ParticipantBinding := none
  /-- Optional public response members read at the same snapshot as the entity. -/
  lookups : List PointLookup := []

/-- Bind an application to an independently defined infrastructure declaration. -/
def realize (app : Application) (infra : Infrastructure) (flows : List FlowBinding := []) :
    Deployment := ⟨app, infra, flows, none, []⟩

/-- The coordinator also owns workflow identities when every entity is remote. -/
def Infrastructure.coordinator? (i : Infrastructure P I B M K) : Option Postgres :=
  match i.resources.filterMap (fun | .postgres p => some p | _ => none) with
  | [p] => some p
  | _ => none

-- A PostgreSQL transaction advisory lock establishes a snapshot before
-- waiting. Keep the first conflicting demand for the diagnostic, without
-- adding source metadata to the portable Gap contract.
private def Deployment.fixedSnapshot? (d : Deployment) : Option (String × IR.Isolation) := do
  for .pack w in d.application.workflows do
    if let some (level, site) := w.isolationSites.find? (·.1 != .readCommitted) then
      return (s!"{(site.map toString).getD w.source} {w.id}@{w.revision}", level)
  for m in d.infrastructure.imports do
    if let some scope := m.scope? then
      if scope.isolation != .readCommitted then
        return (s!"import '{m.collection}'", scope.isolation)
  none

/-- Collect independent mismatches before solver work. Linking, serial workflow
admission and live deployment checks are additional gates. -/
def Deployment.diagnostics (d : Deployment) : List Gap :=
  let i := d.infrastructure
  let accepted := i.admission.acceptLoss?.any fun a =>
    !a.owner.trimAscii.isEmpty && !a.reason.trimAscii.isEmpty
  let needsFlush := d.application.repository matches .durableReceipts
  let journal := match i.processes with
    | .hostLocal => none
    | .postgresJournal name | .postgresReceiptJournal name => some name
  let split := i.placements.any (fun b => some b.resource != journal)
  -- prepare additionally discharges durable receipt requirements on each
  -- resolved authority. The original journal stays coordinator-only.
  let recoverable := needsFlush && (split == (i.processes matches .postgresReceiptJournal _)) &&
    i.admission.acceptLoss?.isNone &&
    i.coordinator?.any (fun p => some p.connection == journal && p.durability == .synchronous)
  let checks : List (Gap × Bool) := [
    (.invalidIdentity, i.id.trimAscii.isEmpty || i.revision == 0 || i.revision >= 2^53),
    (.invalidCoordinator, i.coordinator?.isNone),
    (.invalidVersion, i.coordinator?.any fun p => p.version == 0 || p.version >= 2^53),
    (.unsupportedIsolation, i.coordinator?.any fun p => p.isolation != .readCommitted),
    (.snapshotBeforeSubjectLock, d.fixedSnapshot?.isSome && d.application.entities.any (·.concurrency == .serialized)),
    (.receiptsRequired, !d.application.repository.receipts),
    (.durabilityConflict, needsFlush && i.coordinator?.any (·.durability != .synchronous)),
    (.serializedCommandsUnavailable, i.entities != .keyedTransactions &&
      d.application.entities.any (·.concurrency == .serialized)),
    (.exclusiveTurnsUnavailable, i.entities == .exclusiveTurns),
    (.schedulerUnavailable, journal.isSome && !recoverable),
    (.invalidCapacity, i.admission.capacity == 0 || i.admission.capacity > admissionLimit),
    (.admissionLossUnaccepted, journal.isNone && !accepted)]
  -- A scoped workflow can require both durable storage and handler support.
  -- Reporting either requirement must not mask the other.
  let scopeGaps := d.application.workflows.filterMap fun
    | .pack w =>
      if journal.isNone && hasEventScope (.pack w) then
        some (Gap.scopedHandlersUnavailable ⟨w.id, w.revision⟩)
      else none
  let workflows := d.application.workflows.filterMap fun
    | .pack w =>
      let target : IR.Ref := ⟨w.id, w.revision⟩
      if w.durability == .required && journal.isNone then some (Gap.workflowDurabilityUnavailable target)
      else if w.recovery == .restartAttempt || (w.durability == .optional && w.recovery != .ephemeral)
        then some (Gap.unsupportedAttemptPolicy target)
      else none
  (checks.filter Prod.snd).map Prod.fst ++ (workflows ++ scopeGaps)

/-- Resolve a demand against a single selected resource. The provider cannot
supply its own construction or change its required premises. -/
def Resource.discharge (resource : Resource) (need : Obligation) : Except String Witness := do
  let failFor := fun (why : String) => s!"{need.subject.id}@{need.subject.revision} on {resource.name}: {why}"
  match resource with
  | .projection _ => throw (failFor "projection resources cannot own entities")
  | .postgres p =>
    let [rule] := Infra.postgres.filter (·.requirement == need.requirement)
      | throw (failFor "missing or ambiguous transaction rule")
    if rule.checks.isEmpty || (need.requirement == .«durable-receipts» && p.durability != .synchronous) then
      throw (failFor "unsupported transaction")
    return ⟨need, resource.name, .transaction⟩
  | .cosmos c =>
    if need.requirement == .«serialized-commands» then
      throw (failFor "serialized commands require the transaction to own the state and receipt")
    let [rule] := itemRules.filter (·.requirement == need.requirement)
      | throw (failFor "unsupported item requirement")
    if let .error why := Realization.qualify need.subject rule.features [⟨need.subject, c.offer⟩] then
      let missing := rule.features.filter (!c.offer.provides.contains ·)
      throw (failFor s!"{(Lean.toJson why).compress} missing {(Lean.toJson missing).compress}")
    return ⟨need, resource.name, .conditionalItem⟩

-- Resolve names once. Witness selection and the host projection consume
-- these same resources, including the implicit coordinator bindings.
private def Deployment.resolveStorage (d : Deployment) :
    Except Storage.Error (List (Storage.Decision × Resource)) := do
  let i := d.infrastructure
  let some pg := i.coordinator? | throw .invalidResources
  let names := i.resources.map Resource.name
  unless names.all Get.validPartition && names.eraseDups.length == names.length do
    throw .invalidResources
  let decisions ← Storage.plan d.application i.placements pg.connection
  let routes ← decisions.mapM fun choice => do
    let some resource := i.resources.find? (·.name == choice.resource)
      | throw (.missingResource choice.subject choice.resource)
    if resource matches .projection _ then throw .invalidResources
    -- Both adapters preserve component boundaries. Literal tags use the
    -- same character set as a portable scope. A standalone fixed partition
    -- must still be the bound scope of this profile.
    let valid := choice.components.all fun
      | .fixed value => Get.validPartition value
      | _ => true
    let supported := match choice.components with
      | [] => false
      | [.fixed value] => value == choice.scope
      | parts => parts.length ≤ partitionLimit
    unless valid && supported do
      throw (.unsupportedPartition choice)
    if !choice.indexes.isEmpty && (resource matches .cosmos _) then
      throw (.unsupportedIndexes choice.subject choice.resource choice.indexes)
    if choice.resource == pg.connection && !choice.independent.isEmpty then
      throw (.unexpectedConsent choice.subject)
    return (choice, resource)
  for r in i.resources do
    if let .cosmos c := r then
      let owners := decisions.filter (·.resource == r.name)
      unless owners.length == 1 do throw (.itemOwners r.name (owners.map (·.subject)))
      unless Get.validPartition c.database && Get.validPartition c.container &&
          0 < c.rows && c.rows ≤ 1000 && 0 < c.bytes && c.bytes ≤ 8388608 do
        throw (.invalidItem r.name)
  return routes

/-- Inspect effective routing before solving obligations or opening connections.
Exact independent read consent is checked separately against linked scans. -/
def Deployment.storagePlan (d : Deployment) : Except Storage.Error (List Storage.Decision) := do
  return (← d.resolveStorage).map Prod.fst

-- The item adapter can publish one decision with one row. It cannot hold
-- the row provisional across another task or roll it back on a later abort.
private inductive BlockPosition where
  | outside | first | later

private def checkAuthorities (items : List IR.Ref) (position : BlockPosition) :
    Workflow.Body i r → Except String Unit
  | .saga _ body _ correction next => do
    checkAuthorities items .first body
    checkAuthorities items .first correction
    checkAuthorities items .outside next
  | .atomic _ body next => do
    checkAuthorities items .first body
    checkAuthorities items .outside next
  | .rollback _ handler => checkAuthorities items .outside handler
  | .perform task yes no => do
    unless position matches .outside do
      match task with
      | .invoke (root := root) .. =>
        if items.any (·.id == root.id) then
          unless (position matches .first) && (yes matches .advance) && (no matches .fail _) do
            throw s!"{root.id}: an independent atomic block requires one command with an explicit abort"
      | .read (root := root) .. =>
        if items.any (·.id == root.id) then
          throw s!"{root.id}: independent read inside an atomic block"
      | .forward .. => throw "captured results cannot occur in an atomic block"
      | .someRows q _ =>
        let doc ← q.lower
        if items.any (fun item => scans item doc.definition.plan) then
          throw s!"{q.id}: independent scan inside an atomic block"
    let rest := if position matches .outside then BlockPosition.outside else .later
    checkAuthorities items rest yes
    checkAuthorities items rest no
  | .choice _ yes no | .matchText _ _ yes no => do
    let rest := if position matches .outside then BlockPosition.outside else .later
    checkAuthorities items rest yes
    checkAuthorities items rest no
  | .advance | .done _ | .fail _ => pure ()
  | _ => throw "mixed atomic blocks require a finite serial workflow"

/-- One selected, evidence-bearing channel configuration on an exact resource. -/
structure FlowRealization where
  /-- Logical connection name, resolved against the deployment. -/
  connection : String
  /-- Selected channel configuration, including the assumption revision. -/
  variant : Channel.Variant
  deriving Lean.ToJson

/-- A retained subscription with a typed destination. The application pin
supplies scope and exact operation bodies. Only the checked expressions travel. -/
structure FlowPlan where
  /-- Independent subscriber identity and revision. -/
  target : IR.Ref
  /-- One committed source. Event flows always select an exact publisher. -/
  stream : Storage.Stream
  /-- Demand checked against the selected PostgreSQL channel. -/
  requires : Flow.Requirements
  /-- Scheduling outside the semantic graph. -/
  execution : FlowExecution
  /-- Coherent physical evidence for this binding. -/
  realization : FlowRealization
  /-- Fused predicate and named columns over the source row. -/
  computation : Wire.ComputationSpec
  /-- Exact transition or workflow. -/
  operation : IR.Ref
  /-- Result field selecting a command key. Workflows have no key. -/
  key? : Option String
  /-- Typed argument mapping over selected fields. -/
  arguments : List (String × Wire.Expr String)
  deriving Lean.ToJson

/-- One synchronous transaction closes the command checkpoint gap. -/
def retainedCommands : Channel.Variant := {
  target := ⟨"postgres/commands", 1⟩
  evidence := ⟨"postgres/transaction", 2⟩
  facilities := [.reliableRetry, .durablePending, .occurrenceIdentity, .independentFlows,
                 .exactReplay, .atomicCommandReceipt] }

/-- The journal adds atomic admission, independently of workflow completion. -/
def retainedVariant : Channel.Variant := { retainedCommands with
  target := ⟨"postgres/retained", 2⟩
  facilities := retainedCommands.facilities ++ [.atomicAdmissionReceipt] }

/-- The state table belongs to the same transactional authority. A separate
variant preserves the exact deployment pin of existing stateless flows. -/
def withScan (base : Channel.Variant) : Channel.Variant := { base with
  target := ⟨base.target.id ++ "/scan", 1⟩
  evidence := ⟨"postgres/transaction", 3⟩
  facilities := base.facilities ++ [.atomicScanCheckpoint] }

/-- Retain only live cells while keeping durable occurrence evidence. -/
def withWindows (base : Channel.Variant) : Channel.Variant :=
  let scan := withScan base
  { scan with
    target := ⟨scan.target.id ++ "/windows", 1⟩
    evidence := ⟨"postgres/transaction", 4⟩
    facilities := scan.facilities ++ [.atomicWindowEviction] }

/-- Select the least demanding coherent configuration for the process engine.
No global ordering, protocol duplicate suppression or timed history. -/
def retainedChannel (engine : ProcessExecution) : Channel := {
  target := ⟨"postgres/flows", 5⟩
  payload := .invocation
  variants := let base := match engine with
      | .hostLocal => retainedCommands
      | .postgresJournal .. | .postgresReceiptJournal .. => retainedVariant
    [base, withScan base, withWindows base] }

-- A new commit can publish another event. Until feedback has an explicit
-- progress rule, remove directions reachable only from outside the remaining
-- set. A nonempty fixed point contains a potential cycle, even across a
-- workflow command or compensation arm.
private def checkFeedback (plan : RelationalFlow.Plan) : Except String Unit := do
  let mut remaining := plan.routes
  for _ in [:remaining.size] do
    let next := remaining.filter fun r => (remaining.any fun upstream =>
      let op := upstream.flow.declaration.destination
      let source := r.flow.declaration.origin
      op == source || (plan.graph.outgoing op).any fun e =>
        e.use == .calls && e.destination == source)
    if next.isEmpty then return
    if next.size == remaining.size then
      throw s!"unsupported flow feedback {next.toList.map fun r => r.flow.declaration.target.id}"
    remaining := next

private def Deployment.prepareFlows (d : Deployment) : Except String (List FlowPlan) := do
  if d.flows.isEmpty then return []
  unless d.application.repository matches .durableReceipts do
    throw "relational flows require durable command receipts"
  let some primary := d.infrastructure.coordinator? | throw "missing flow coordinator"
  for binding in d.flows do
    let id := binding.flow.target.id
    unless binding.execution.valid do throw s!"{id}: invalid flow execution policy"
    let .postgres p := binding.channel | throw s!"{id}: unsupported flow channel"
    unless p == primary do
      throw s!"{id}: flow channel requires the exact PostgreSQL coordinator"
  let plan ← d.application.linkFlows (d.flows.map (·.flow))
  checkFeedback plan
  let channel := retainedChannel d.infrastructure.processes
  let report ← (channel.assess plan.flows).mapError (Lean.toJson · |>.compress)
  let some selected := report.selected? |
    throw s!"unsupported retained channel {(Lean.toJson report).compress}"
  let mut plans := #[]
  for route in plan.routes, binding in d.flows do
    let decl := route.flow.declaration
    let .definition _ operation := decl.destination | throw "missing flow destination"
    if (plan.graph.outgoing decl.destination).any (·.use matches .stages _) then
      throw "participant.exclusiveStart"
    if route.mapping.key.isNone && (d.infrastructure.processes matches .hostLocal) then
      throw s!"{decl.target.id}: flow workflow requires durable admission"
    plans := plans.push (⟨decl.target, route.composition.relation.source, decl.requires,
      binding.execution, ⟨primary.connection, selected⟩, route.computation,
      operation, route.mapping.key, route.mapping.arguments⟩ : FlowPlan)
  return plans.toList

/-- Exact nested model bytes preserve the application's independent digest.
The driver fingerprints the entire composition separately. -/
structure DeploymentSpec (M : Type) where
  /-- Versioned deployment protocol. -/
  profile : String
  /-- Binding and scoped acceptance. -/
  infrastructure : Infrastructure Placement Storage.ImportPlan BackfillPlan MaterializedTable IR.KeyedPlan
  /-- Checked resource and rule for every entity obligation, in application order. -/
  witnesses : List Witness
  /-- Query contracts independent of placement. -/
  publications : List PublicationPlan
  /-- GET aliases, possibly empty, in API declaration order. -/
  materializedGets : List MaterializedGet
  /-- Deployment-only collection GETs, keyed by stream identity. -/
  streamGets? : Option (List MaterializedGet)
  /-- Keyed GET and PUT contracts admitted against exact table grants. -/
  corrections? : Option (List IR.Application.Correction)
  /-- Deployment-local grouped responses with exact executable query documents. -/
  groupedReads? : Option (List (IR.Application.GroupPolicy × M))
  /-- Point projections joined to scope-local keyed values. -/
  lookups? : Option (List LookupPlan)
  /-- Private relational flow bindings. Omitted for existing deployments. -/
  flows? : Option (List FlowPlan)
  /-- Optional private receivers committed with participant progress. -/
  participant? : Option (Protocol.ParticipantPlan M)
  /-- Verified application model. -/
  program : M
  deriving Lean.ToJson

-- Private consumers let the normal linker check the exact query contract
-- without inventing a public endpoint for a worker-only deployment.
private def Deployment.publications (d : Deployment) :=
  d.infrastructure.pagePublication?.toList ++ d.infrastructure.keyedPublications?.getD []

private def Deployment.privateQueries (d : Deployment) : List Handler :=
  d.publications.flatMap fun p => match p.computation? with
  | some (.rows _ _ q _) => [.catalog q]
  | some (.ordered _ _ view _) => [.catalog view.query]
  | none => []

-- A supplied route is only a reader. Resolve its contract separately from
-- the computation and reject even same-shaped queries with different bodies.
private def PagePublication.lower (p : PagePublication) (linked : IR.Application.Definition) :
    Except String (PagePublication IR.KeyedPlan × IR.Query.Document) := do
  if p.computation?.isNone && p.control?.isNone then throw "legacy publication requires control"
  let reader ← p.endpoint?.mapM fun endpoint => do
    let some (.view _ _ target policy) := linked.endpoints.find? (fun
      | .view name .. => name == endpoint | _ => false) | throw "expected ordered GET view"
    return (target, policy)
  let plan ← p.computation?.mapM KeyedMaterialization.lower
  let some target := (plan.map (·.1.query)).orElse (fun _ => reader.map Prod.fst)
    | throw "missing keyed computation"
  let some query := linked.queries.find? (·.target == target) | throw "missing publication query"
  if let some (keyed, _) := plan then
    if let some (t, policy) := reader then
      let .ordered projected := keyed.result | throw "expected ordered publication reader"
      unless t == target && policy == projected do throw "publication reader mismatch"
  let projection := match plan with
    | some (k, _) => match k.result with | .ordered v => some v | .rows .. => none
    | none => reader.map Prod.snd
  if let some policy := projection then
    unless policy.parent.isNone && policy.take?.isSome && policy.columns.all (·.2.steps.isEmpty) do
      throw "expected bounded flat array view"
  let params ← query.keyLayout
  let keyFields? ← match p.keyFields? with
    | none => do
      unless params.length == 1 && params.all (·.2 == .text) do
        throw "use publishBy for typed or composite keys"
      pure none
    | some fields => do
      unless p.endpoint?.isNone && p.column == "key" && fields.length == params.length do
        throw "expected one projected column per parameter and no text reader"
      let ordered ← params.mapM fun (name, _) => do
        let some (_, column) := fields.find? (·.1 == name) | throw s!"missing key parameter {name}"
        return (name, column)
      pure (some ordered)
  return ({ p with computation? := plan.map Prod.fst, keyFields? }, query)

/-- Project checked decisions into the existing host profile. Explicit and
inherited coordinator placements share the same transaction and journal. -/
private def Deployment.prepare (d : Deployment)
    (program : Thunk (Except String IR.Application.Definition) :=
      Thunk.mk fun _ => d.application.lowerChecking d.privateQueries) :
    Except String (DeploymentSpec Lean.Json) := do
  let gaps := d.diagnostics
  unless gaps.isEmpty do
    let summary := s!"deployment blocked {(Lean.toJson gaps).compress}"
    if gaps.contains .snapshotBeforeSubjectLock then
      if let some (owner, level) := d.fixedSnapshot? then
        throw s!"{summary} {owner} requests {(Lean.toJson level).compress}. A serialized entity needs a fresh read after its subject lock. Use .readCommitted if it meets the transaction requirements, or revise the concurrency strategy."
    throw summary
  -- Owned child settlement is implemented for serial workflows only.
  let hasScopes := d.application.workflows.any hasEventScope
  if hasScopes then
    for doc in (← program.get).workflows do
      let blocks := doc.definition.continuations
      for b in doc.definition.entry :: blocks.map Prod.snd do
        let .effect (.fork branches _ join) := b | continue
        let some (.effect (.join {mode := .eventScope handlers, ..} _)) := blocks.lookup join | continue
        let labels ← IR.Process.EventScope.members join branches handlers blocks
        if labels.any (fun label => blocks.lookup label matches some (.effect (.invokeOwned ..))) then
          throw s!"{doc.target.id}: PostgreSQL does not support child invocation inside event scopes"
  let backfill? ← d.infrastructure.backfill?.mapM Backfill.lower
  if let some b := backfill? then
    unless d.infrastructure.coordinator?.any (·.durability == .synchronous) do
      throw "backfill requires synchronous PostgreSQL"
    let tables := d.infrastructure.readTables?.getD []
    let mut destinations := [b.table]
    for (target, _) in b.outputs do
      let some t := tables.find? (·.subject == target) | throw s!"unbound backfill output {target.id}"
      if destinations.contains t.table then throw "backfill requires distinct physical tables"
      destinations := t.table :: destinations
  let feeds := d.infrastructure.outboxes?.getD []
  let tables := d.infrastructure.readTables?.getD []
  for t in tables do
    if d.application.entities.any (fun m => m.root.id == t.subject.id) then
      throw s!"{t.subject.id}: readTable '{t.table}' conflicts with Application.entities. Keep the source in the query catalog and readTables? only. Remove its entity module and seed import."
  let flows ← d.prepareFlows
  let views := d.infrastructure.streamStores?.getD []
  let stores := views ++ flows.map fun f => ({ view := {
    stream := f.stream, subscription? := some f.target, maintenance := .asynchronous .eventual
  } } : StreamStore)
  let validName := fun (n : String) =>
    !n.trimAscii.isEmpty && n.utf8ByteSize <= 63 && !n.contains '\x00'
  let queues := d.infrastructure.incrementalPages?.bind (·.inboxes?)
  let inboxes := queues.getD []
  let physical := tables.map (·.table) ++ feeds.map (·.config.table) ++ inboxes.map (·.config.table)
  unless physical.eraseDups == physical do throw "expected distinct read, outbox and inbox tables"
  unless (d.infrastructure.outboxes?.isNone || !feeds.isEmpty) &&
      (feeds.map (·.subject)).eraseDups.length == feeds.length do
    throw "empty or ambiguous outbox bindings"
  for feed in feeds do
    let f := feed.config
    let names := [f.identity, f.before, f.after]
    unless (f.table :: names).all validName && names.eraseDups == names &&
        tables.any (·.subject == feed.subject) do
      throw s!"{f.table}: invalid outbox image binding"
    unless stores.any (fun store => match store.view.stream with
        | .updates s => s.subject == feed.subject | _ => false) do
      throw s!"{f.table}: unused outbox binding"
  unless (queues.isNone || !inboxes.isEmpty) &&
      (inboxes.map (·.subject)).eraseDups.length == inboxes.length do
    throw "empty or ambiguous page inbox bindings"
  for inbox in inboxes do
    let p := inbox.config
    unless [p.poll, p.table, p.key].all validName && tables.any (·.subject == inbox.subject) do
      throw s!"{p.table}: invalid page inbox binding"
  let grouped := d.infrastructure.keyedPublications?.isSome
  if grouped && (d.infrastructure.pagePublication?.isSome || d.publications.isEmpty ||
      d.publications.length > keyedPublicationLimit || d.publications.any (·.computation?.isNone)) then
    throw s!"expected 1 to {keyedPublicationLimit} named publications without a singleton binding"
  if !grouped && d.publications.any (·.keyFields?.isSome) then
    throw "use keyedPublications for projected keys"
  let mut lowered : Array (PagePublication IR.KeyedPlan) := #[]
  let mut streamGets := []
  if d.infrastructure.incrementalPages?.isSome && d.infrastructure.pagePublication?.isNone then
    throw "incremental refresh requires page publication"
  if d.infrastructure.streamStores?.isSome && views.isEmpty then throw "empty stream store list"
  if !d.publications.isEmpty || !stores.isEmpty ||
      d.application.apis.any (fun api => api.endpoints.any (· matches .streamGet ..)) then
    let linked ← program.get
    unless d.infrastructure.coordinator?.any (·.durability == .synchronous) &&
        !d.infrastructure.resources.any (· matches .cosmos _) do
      throw "capture requires one synchronous coordinator"
    let mut paths := []
    let mut ids := []
    for store in stores do
      let stream := store.view.stream
      linked.checkSubscription store.view
      let target := store.view.target
      if ids.contains target.id then throw s!"duplicate subscription '{target.id}'"
      let id := stream.target.id
      unless stores.all (fun other => other.view.stream.target.id != id || other.view.stream == stream) do
        throw s!"conflicting stream '{id}'"
      ids := target.id :: ids
      unless store.view.maintenance == .asynchronous .eventual do
        throw s!"{id}: expected asynchronous eventual occurrence delivery"
      if let .updates update := stream then
        unless (d.infrastructure.readTables?.getD []).any (·.subject == update.subject) do
          throw s!"{id}: missing exact change source"
      if let some path := store.control? then
        paths := paths ++ [path ++ "/pause", path ++ "/resume", path ++ "/replay"]
    for endpoint in linked.endpoints do
      if let .streamGet name path required := endpoint then
        unless views.any (·.view == required) do throw s!"{name}: missing matching stream store"
        streamGets := MaterializedGet.mk name path required.target :: streamGets
    for p in d.publications do
      unless d.infrastructure.resources.all (·.name != p.connection) &&
          Get.validPartition p.connection && Get.validPartition p.alias && p.alias == p.alias.toLower &&
          p.alias.utf8ByteSize <= 200 && p.alias.toList.head?.any Char.isAlphanum &&
          !p.items.isEmpty && p.items != p.column && 0 < p.maxKeys && p.maxKeys <= 1024 do
        throw "invalid page publication resource, document or key bound"
      paths := p.control?.toList ++ paths
      if let some path := d.infrastructure.incrementalPages?.bind (·.control?) then
        paths := paths ++ [path ++ "/pause", path ++ "/resume"]
      let (publication, q) ← p.lower linked
      for prior in lowered do
        if prior.alias == publication.alias ||
           prior.computation?.map (·.target.id) == publication.computation?.map (·.target.id) ||
           (prior.endpoint?.isSome && prior.endpoint? == publication.endpoint?) then
          throw s!"duplicate materialization, alias or reader for {publication.alias}"
      lowered := lowered.push publication
      let some src := q.definition.sources.find? (·.id == p.subject.id)
        | throw "missing enumeration source"
      let .declared ref identity partition := src.subject | throw "expected stored publication source"
      let (columns, _) ← (Wire.fields false src.schema.shape).run {}
      let params ← q.keyLayout
      let fields := (publication.keyFields?.getD []).map Prod.snd
      for ((name, kind), col) in params.zip (if fields.isEmpty then [p.column] else fields) do
        unless ref == p.subject && col != identity && col != partition &&
            columns.contains (col, kind) && !(d.infrastructure.readTables?.getD []).any
              (fun t => t.subject == ref && t.scaled?.any (·.field == col)) do
          throw s!"{p.alias}: invalid stored key column {col} for {name}"
      for inbox in inboxes do
        unless q.definition.sources.any (fun source => match source.subject with
            | .declared target .. => target == inbox.subject
            | .external _ => false) do
          throw s!"{inbox.config.table}: expected a publication query input"
      unless (d.infrastructure.readTables?.getD []).any (·.subject == p.subject) &&
          q.definition.sources.any (·.id == p.subject.id) do
        throw "expected bounded array view over publication key source"
    unless paths.eraseDups.length == paths.length do throw "duplicate consumer route"
    for route in paths do
      unless route.startsWith "/" && ((route.splitOn "/").drop 1).all Get.validPartition do
        throw "invalid consumer route"
      let parts := IR.Application.Segment.parse route
      for endpoint in linked.endpoints do
        for (_, _, _, other) in endpoint.routes do
          if IR.Application.Segment.overlaps true parts other then throw "ambiguous publication control"
      if let some b := backfill? then
        for path in [b.path, b.path ++ "/pause", b.path ++ "/resume"] do
          if IR.Application.Segment.overlaps true parts (IR.Application.Segment.parse path) then
            throw "publication control overlaps backfill"
  let mut corrections := []
  let mut groupedReads := []
  let mut readIds := []
  if tables.any (·.writable?.isSome) || d.application.apis.any (fun api =>
      api.endpoints.any (fun e => (e matches .correction ..) || (e matches .grouped ..))) then
    let linked ← program.get
    for endpoint in linked.endpoints do
      if let .grouped policy query := endpoint then
        if readIds.contains query.target.id then throw "duplicate grouped query"
        readIds := query.target.id :: readIds
        for source in query.definition.sources do
          unless linked.queries.any (·.definition.sources.contains source) do
            throw s!"{policy.name}: no matching catalog source {source.id}"
        groupedReads := (policy, ← query.toJsonModel) :: groupedReads
      if let .correction c := endpoint then
        unless tables.any (fun t => t.subject == c.subject && t.keys == c.keys &&
            t.writable? == some c.field) do
          throw s!"{c.name}: missing exact correction grant for {c.subject.id}.{c.field}"
        corrections := c :: corrections
    for t in tables do
      if let some field := t.writable? then
        unless corrections.any (fun c => c.subject == t.subject && c.field == field) do
          throw s!"{t.table}: unused correction grant"
  if let some tables := d.infrastructure.readTables? then
    let linked ← program.get
    if let some b := backfill? then
      for endpoint in linked.endpoints do
        for (_, _, _, parts) in endpoint.routes do
          for path in [b.path, b.path ++ "/pause", b.path ++ "/resume"] do
            if IR.Application.Segment.overlaps true parts (IR.Application.Segment.parse path) then
              throw s!"ambiguous backfill route {path}"
    if tables.isEmpty then throw "expected at least one read table"
    let mut seen := []
    for t in tables do
      if t.table.trimAscii.isEmpty || t.table.utf8ByteSize > 63 || t.table.contains '\x00' ||
         t.keys.isEmpty || t.keys.contains "" || t.keys.eraseDups != t.keys ||
         seen.contains t.subject.id then
        throw s!"invalid or duplicate read table for {t.subject.id}"
      let mut used := false
      for q in linked.queries do
        for s in q.definition.sources do
          if s.id == t.subject.id then
            let .declared ref identity partition := s.subject
              | throw s!"expected declared read table {s.id}"
            let (fields, _) ← (Wire.fields false s.schema.shape).run {}
            let columns := fields.filter fun f => f.1 != identity && f.1 != partition
            if ref != t.subject || columns.length > 50 || columns.any (fun (name, _) =>
                name.trimAscii.isEmpty || name.utf8ByteSize > 63 || name.contains '\x00') then
              throw s!"invalid read table revision or columns for {s.id}"
            if let some field := t.writable? then
              unless columns.any (fun (n,k) => n == field && (k matches .integer)) do
                throw s!"{t.table}: expected stored integer correction field"
            if let some scale := t.scaled? then
              unless scale.factor > 0 && scale.factor <= 2147483647 &&
                  !scale.precise.trimAscii.isEmpty && scale.precise.utf8ByteSize <= 63 &&
                  !scale.precise.contains '\x00' && !fields.any (·.1 == scale.precise) &&
                  columns.any (fun (n,k) => n == scale.field && (k matches .integer)) do
                throw s!"invalid scaled read for {s.id}"
            for store in stores do
              let .updates stream := store.view.stream | continue
              if stream.subject == ref then
                for field in stream.changed :: stream.columns.map (·.field) do
                  unless columns.any (fun (n, k) => n == field && (k matches .text)) do
                    throw s!"{stream.target.id}: expected stored text field '{field}'"
            if let some b := backfill? then b.checkOutput ref columns
            for key in t.keys do
              unless columns.any (fun (n, k) => n == key && (k matches .text)) do
                throw s!"expected direct stored text key {s.id}.{key}"
            used := true
      unless used do throw s!"unbound read table for {t.subject.id}. Include the schema in the catalog of a query registered in Application.queries."
      seen := t.subject.id :: seen
  let routes ← d.resolveStorage.mapError (fun e => s!"storage blocked {(Lean.toJson e).compress}")
  -- Check the reverse direction too, even without external tables. Use the
  -- same catalog entries as Query.lower and the actual root placements.
  -- Storage proofs need no workflow lowering. Linking separately unifies
  -- the full schema and key selectors for each versioned entity.
  for .pack (db := db) q in d.application.queries do
    for ⟨_, source⟩ in db.entries do
      let subject : IR.Ref := ⟨source.id, source.revision⟩
      unless tables.any (·.subject == subject) || routes.any (·.1.subject == subject) do
        let reason := s!"unbound query source '{source.id}' at revision {source.revision}"
        throw s!"{q.source} {q.id}@{q.revision}: {reason}. Check the revision and bind the source with readTable in Infrastructure.readTables? or its owning root in Application.entities."
  let mut lookups := []
  if !d.lookups.isEmpty then
    unless routes.all (fun (_,r) => r matches .postgres _) do
      throw "point lookups require one PostgreSQL authority"
    let linked ← program.get
    for source in d.lookups do
      let plan ← source.lower linked
      if tables.any (·.table == plan.table) || lookups.any (fun (other : LookupPlan) =>
          other.table == plan.table || other.endpoint == plan.endpoint) then
        throw s!"{plan.endpoint}: duplicate lookup endpoint or table {plan.table}"
      lookups := plan :: lookups
  let ws ← (← obligations d.application).mapM fun need => do
    let some (_, resource) := routes.find? (fun (c, _) => c.subject == need.subject)
      | throw s!"{need.subject.id}: unresolved storage obligation"
    resource.discharge need
  let mut models := #[]
  let mut materializations : Array MaterializedTable := #[]
  let mut gets := #[]
  -- Keep entity-only assurance independent of endpoint and workflow lowering.
  if !d.infrastructure.materializations.isEmpty ||
      d.application.apis.any (fun api => api.endpoints.any (· matches .materialized ..)) then
    let linked ← program.get
    for binding in d.infrastructure.materializations do
      let (m, table) ← (binding.lower linked).mapError fun e => s!"{binding.source}: {e}"
      let .declared subject .. := m.projection.owner.subject | throw "expected local source"
      let some (choice, .postgres pg) := routes.find? (fun (c, _) => c.subject == subject)
        | throw "materialization requires a local PostgreSQL source"
      if table.resource != pg.connection then
        unless m.maintenance matches .asynchronous _ do
          throw "transactional materialization requires the source coordinator"
        unless d.infrastructure.resources.any (fun r =>
          (r matches .projection _) && r.name == table.resource) do
          throw s!"unknown projection database '{table.resource}'"
      unless pg.durability == .synchronous &&
          (choice.components == [.scope] || choice.components == [.fixed choice.scope]) &&
          !routes.any (fun (_, r) => r matches .cosmos _) do
        throw s!"{binding.source}: materialization requires the synchronous source coordinator"
      if materializations.any (·.target.id == table.target.id) then
        throw s!"duplicate materialization '{table.target.id}'"
      if materializations.any (·.table == table.table) ||
         (d.infrastructure.readTables?.getD []).any (·.table == table.table) ||
         backfill?.any (·.table == table.table) then
        throw s!"materialization requires a dedicated table '{table.table}'"
      models := models.push m
      materializations := materializations.push table
    for endpoint in linked.endpoints do
      if let .materialized name path required := endpoint then
        unless models.contains required do throw s!"{name}: missing matching materialization store"
        gets := gets.push (MaterializedGet.mk name path required.projection.target)
  for resource in d.infrastructure.resources do
    if let .projection target := resource then
      unless target.durability == .synchronous && target.isolation == .readCommitted &&
          0 < target.version && target.version < 2^53 &&
          materializations.any (·.resource == target.connection) do
        throw s!"unused or unsupported projection database '{target.connection}'"
  let publications ← models.toList.mapM fun m => do
    return PublicationPlan.mk (← Wire.readDefinition m.projection) m.key m.maintenance
  let placements := routes.filterMap fun
    | (c, r) =>
      let parts := if c.components == [.fixed c.scope] then [.scope] else c.components
      if (r matches .postgres _) && parts == [.scope] && c.indexes.isEmpty then none
      else some (Placement.mk c.subject c.resource parts c.independent
        (if c.indexes.isEmpty then none else some c.indexes))
  if d.application.workflows.any (fun | .pack w => !w.isolations.isEmpty) then
    unless d.infrastructure.processes matches .hostLocal do
      for .pack w in d.application.workflows do
        if w.atomicIsolation?.isSome then
          throw s!"{w.source} {w.id}@{w.revision} [workflow.admission] Whole-attempt atomic workflows require host-local admission. Use lexical atomic blocks for journaled execution."
    let items := routes.filterMap fun (choice, r) =>
      if r matches .cosmos _ then some choice.subject else none
    unless items.isEmpty do
      unless d.infrastructure.processes matches .postgresReceiptJournal _ do
        throw "mixed atomic blocks require the independent receipt journal"
      for .pack w in d.application.workflows do
        unless w.isolations.isEmpty do
          w.checkScopes
          (checkAuthorities items .outside w.body).mapError fun reason =>
            s!"{w.id}@{w.revision}: {reason}"
  let imports ← Storage.planImports d.application d.infrastructure.imports
  -- The Cosmos profile fixes its membership at installation. An installed
  -- batch requires one transaction for both references and writes.
  if imports.any (·.mode != .seed) && routes.any (fun (_, r) => r matches .cosmos _) then
    throw "insert, upsert and invoke require a single PostgreSQL authority"
  let ordered := lowered.toList.mergeSort fun a b =>
    (a.computation?.map (·.target.id)).getD "" ≤ (b.computation?.map (·.target.id)).getD ""
  let infra := { d.infrastructure with
    pagePublication? := if grouped then none else ordered.head?
    keyedPublications? := if grouped then some ordered else none
    placements, imports, backfill?, materializations := materializations.toList }
  let participant ← d.participant?.mapM fun b => do
    let some primary := infra.coordinator? | throw "participant.wrongAuthority"
    unless primary.durability == .synchronous && routes.all (fun (_,r) => r matches .postgres _) do
      throw "participant.wrongAuthority"
    b.lower d.application primary.connection (infra.processes == .postgres primary)
  let profile := if (infra.readTables?.getD []).any (·.scaled?.isSome)
    then scaledDeploymentProfile else deploymentProfile
  let profile := if hasScopes then profile ++ eventScopeExtension else profile
  return ⟨profile, infra, ws, publications, gets.toList,
    if streamGets.isEmpty then none else some streamGets.reverse,
    if corrections.isEmpty then none else some corrections.reverse,
    if groupedReads.isEmpty then none else some groupedReads.reverse,
    if lookups.isEmpty then none else some lookups.reverse,
    if flows.isEmpty then none else some flows, participant, .null⟩

-- Some assurance checks need only the storage model. Force the shared
-- application definition here even for deployments without external inputs.
private def Deployment.linked (d : Deployment) : Except String IR.Application.Definition := do
  let program := Thunk.mk fun _ => d.application.lowerChecking d.privateQueries
  let _ ← d.prepare program
  program.get

/-- Check application links, workflow guards, read tables and import bindings
in the editor with `#eval IO.ofExcept deployment.checkLinks`. No solver, export
or database is involved. Verified export still checks transition obligations. -/
def Deployment.checkLinks (d : Deployment) : Except String Unit :=
  d.linked.map fun _ => ()

/-- Compile the static part of the assurance report independently of live observations. -/
def Deployment.assurance (d : Deployment) : Except String (List Witness) :=
  d.prepare.map (·.witnesses)

/-- Inspect the same statically checked flow contracts and physical bindings
that verified export uses. No connection is opened and no live evidence is assumed. -/
def Deployment.flowPlans (d : Deployment) : Except String (List FlowPlan) :=
  d.prepare.map fun spec => spec.flows?.getD []

/-- Inspect the asynchronous consumers of the checked deployment. Inline
transactional views have no independent worker. A remote projection publishes
replacements before releasing source-owned tickets. -/
def Deployment.executionPlans (d : Deployment) : Except String (List Channel.Execution.Plan) := do
  let spec ← d.prepare
  let some pg := spec.infrastructure.coordinator? | throw "missing deployment coordinator"
  let flows := (spec.flows?.getD []).map fun f =>
    Channel.Execution.explain f.target f.realization.connection .local
  let views := (spec.infrastructure.streamStores?.getD []).map fun s =>
    Channel.Execution.explain s.view.target pg.connection .local
  let mut projections := #[]
  for model in spec.publications, table in spec.infrastructure.materializations do
    if model.maintenance matches .asynchronous _ then
      let progress := if table.resource == pg.connection then
        Channel.Execution.Progress.local else .redeliverable
      projections := projections.push (Channel.Execution.explain table.target table.resource progress)
  return flows ++ views ++ projections.toList

/-- Include consumers with no public route after checking the composition.
Only semantic views enter the graph. Tables, queues and poll routines stay
in the deployment plan. No live connection or solver is needed. -/
def Deployment.interactions (d : Deployment) : Except String InteractionGraph := do
  let linked ← d.linked
  let streams := (d.infrastructure.streamStores?.getD []).map (·.view)
  let views ← d.infrastructure.materializations.mapM fun store => IR.Materialization.lower store.model
  InteractionGraph.derive linked streams views (d.flows.map (·.flow.site))

/-- Conditional storage satisfaction. The exact witnesses must cover all obligations
in order and their runtime checks and residual premises must hold. This makes no
claim about scheduling, query consent, or the truth of vendor guarantees. -/
def Satisfies (d : Deployment) (e : Evidence) : Prop :=
  ∃ ws, d.assurance = .ok ws ∧ obligations d.application = .ok (ws.map Witness.obligation) ∧
    ∀ w ∈ ws, w.Supported e

/-- Export only after deployment diagnostics, linking and verification succeed. -/
def Deployment.exportVerified (d : Deployment) : IO Unit := do
  let spec ← IO.ofExcept d.prepare
  let infra := spec.infrastructure
  let (linked, program) ← d.application.verifiedDeployment d.privateQueries
  if spec.participant?.isNone && linked.workflows.any (fun w => !w.definition.continuations.isEmpty) then
    let graph ← IO.ofExcept (InteractionGraph.derive linked)
    if graph.edges.any (·.use matches .stages _) then throw (IO.userError "participant.unbound")
  for p in infra.placements do
    if infra.coordinator?.any (·.connection == p.resource) then continue
    let actual := linked.queries.toList.filterMap fun q =>
      if scans p.subject q.definition.plan then some q.target else none
    unless actual.length == p.independent.length && actual.all (p.independent.contains ·) do
      throw (IO.userError s!"{p.subject.id}: expected exact independent read consent")
  IO.println (Lean.toJson ({ spec with program } : DeploymentSpec Lean.Json)).compress

end Cohesive.Infra
