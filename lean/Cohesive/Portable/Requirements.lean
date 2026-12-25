import Cohesive.Portable.ApplicationIR

/-!
# Application interpreter requirements

Requirements cover the whole linked catalog, including private commands.
These are semantic capabilities. Database placement and limits are separate
decisions made when binding a deployment.
-/
namespace Cohesive.Portable.IR

/-- The application/1 vocabulary. Constructor names are the wire tokens.
Keep them in ASCII order so derived ordering agrees with the manifest.
The Rust generator checks this order before emitting the codec. -/
inductive Capability where
  /-- One entity commit is atomic. -/
  | «atomic-entity»
  /-- State and the step's replay evidence publish together. -/
  | «atomic-receipts»
  /-- Transactional execution of a whole attempt or an explicit block. -/
  | «atomic-workflows»
  /-- Singleton cardinality mismatches have executable failure branches. -/
  | «cardinality-handlers»
  /-- Queries can resolve named source catalogs. -/
  | «catalog-query»
  /-- Integer operations check the signed 64-bit range. -/
  | «checked-i64»
  /-- Atomically reject an occupied key on a creation command. -/
  | «create-if-absent»
  /-- Command bindings can return a decision or a point projection. -/
  | decision
  /-- An atomic entity decision survives host recovery. -/
  | «durable-atomic-entity»
  /-- Both the row and its receipt survive a restart. -/
  | «durable-receipts»
  /-- Retain admissions, resume pending workflows automatically and retain terminal results. -/
  | «durable-workflows»
  /-- Closed case identities map to stable wire tokens. -/
  | enums
  /-- HTTP request and response bindings. -/
  | http
  /-- Bind a JSON or constant command and project its receipt. -/
  | «http-action»
  /-- Paired workflow admission and observation with retained request identities. -/
  | «http-admission»
  /-- Keyed HTTP workflow with a transactional result query. -/
  | «http-transaction»
  /-- Bounded GET projections of collected catalog results. -/
  | «http-view»
  /-- Entity creation from a declared template. -/
  | initializers
  /-- Line-delimited request bindings. -/
  | «json-lines»
  /-- Ordered emission intents with independently versioned payloads. -/
  | «named-events»
  /-- Composable read selectors with explicit presence and multiplicity. -/
  | navigation
  /-- Query results preserve encounter order and multiplicity. -/
  | «ordered-bags»
  /-- Ordered offset or exclusive keyset windows. -/
  | pagination
  /-- Point projections over an entity row. -/
  | «point-reads»
  /-- Pair projections with an explicit missing-row policy. -/
  | «projected-joins»
  /-- Reusable validation contracts. -/
  | refinements
  /-- Ordered and partition-wide exact sums. -/
  | «relational-windows»
  /-- Recover committed participants in reverse order on a declared abort. -/
  | «saga-compensation»
  /-- Cooperating commands hold authority from the subject read through receipt publication. -/
  | «serialized-commands»
  /-- Explicit service operation membership and checked result dependencies. -/
  | «service-operations»
  /-- Entity state, command validation and transition execution. -/
  | transitions
  /-- Linked processes including private calls. -/
  | workflows
  deriving BEq, Ord, Lean.ToJson, Lean.FromJson

/-- The ordered logical query profile shared by standalone and embedded queries. -/
def Query.requirements (plan : Query.Node a r) : List Capability :=
  [.«catalog-query», .«ordered-bags», .«checked-i64»] ++ (if plan.anyOperator (· matches .page ..) then [.pagination] else []) ++
    (if plan.anyOperator (· matches .join ..) then [.«projected-joins»] else []) ++
    (if plan.anyOperator (· matches .sumOver ..) then [.«relational-windows»] else [])

/-- Storage requirement shared by the application manifest and resource witnesses. -/
def repositoryCapability : Repository → Capability
  | .atomicEntity => .«atomic-entity»
  | .durableAtomicEntity => .«durable-atomic-entity»
  | .atomicReceipts => .«atomic-receipts»
  | .durableReceipts => .«durable-receipts»

/-- Derive the minimal set of application profile features in stable tag order.
Each feature denotes the complete corresponding language fragment at revision 1. -/
def Application.Definition.requirements (d : Application.Definition) : List Capability := Id.run do
  let mut tags : Std.TreeSet Capability := {}
  if d.service?.isSome then tags := tags.insert .«service-operations»
  if !d.entities.isEmpty then
    tags := tags.insert .transitions
    tags := tags.insert (repositoryCapability d.repository)
  for group in d.entities do
    if group.concurrency == .serialized then tags := tags.insert .«serialized-commands»
    if !group.state.queries.isEmpty then tags := tags.insert .«point-reads»
    if !group.state.creates.isEmpty then tags := tags.insert .initializers
    for op in group.transitions do
      if let some (.absent _) := op.subject then tags := tags.insert .«create-if-absent»
      if op.requiresArithmetic then tags := tags.insert .«checked-i64»
      if !op.enums.isEmpty then tags := tags.insert .enums
      let t := op.document.definition
      if let .closed (.named (_ :: _)) _ := t.outputs then tags := tags.insert .«named-events»
      if !t.observation.fields.isEmpty || !t.input.fields.isEmpty then
        tags := tags.insert .refinements
  for q in d.queries do
    for tag in Query.requirements q.definition.plan do tags := tags.insert tag
    if !q.definition.enums.isEmpty then tags := tags.insert .enums
  for w in d.workflows do
    tags := (tags.insert .workflows).insert .enums
    if w.definition.atomicIsolation.isSome || w.definition.entry.hasScopes then tags := tags.insert .«atomic-workflows»
    if w.definition.entry.hasCardinalityHandlers ||
        w.definition.continuations.any (·.2.hasCardinalityHandlers) then
      tags := tags.insert .«cardinality-handlers»
    if w.definition.entry.hasSaga then tags := tags.insert .«saga-compensation»
    if w.definition.durability == .required then tags := tags.insert .«durable-workflows»
    if !w.definition.input.fields.isEmpty then tags := tags.insert .refinements
  for endpoint in d.endpoints do
    match endpoint with
    | .jsonLines .. => tags := tags.insert .«json-lines»
    | .grouped .. | .correction .. | .streamGet .. => tags := tags.insert .http
    | .materialized .. => tags := (tags.insert .http).insert .«point-reads»
    | .view .. => tags := ((tags.insert .http).insert .«http-view»).insert .navigation
    | .transaction .. => tags := (tags.insert .http).insert .«http-transaction»
    | .admission .. => tags := (tags.insert .http).insert .«http-admission»
    | .http route =>
      tags := tags.insert .http
      if let .command _ options := route.operation then
        match options.reply with
        | .standard => pure ()
        | .action .. => tags := (tags.insert .decision).insert .«http-action»
        | _ => tags := tags.insert .decision
  return tags.toList

end Cohesive.Portable.IR
