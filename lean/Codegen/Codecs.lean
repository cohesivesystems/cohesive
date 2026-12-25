import Cohesive.Protocol.External
import Cohesive.Relations.PageSource
import Lean
import Cohesive.Deployment
import Cohesive.IndexAdvice
import Cohesive.Adapters.ChangeFeed
import Cohesive.Portable.FrameWire
import Cohesive.Portable.RuntimeWire
import Cohesive.Portable.RuntimeStatus
import Cohesive.Portable.PlacementWire
import Cohesive.Portable.ApplicationWire
import Cohesive.Portable.InteractionWire
import Cohesive.Portable.QueryWire
import Cohesive.Portable.WorkflowWire
import Cohesive.Portable.Schedule

/-!
# Generate the Rust application codecs

Inspect the actual Lean declarations. Proof arguments have no wire
representation. Numeric widths, transparent layouts and result-only
variants are explicit decisions of this profile. Unknown types fail
generation rather than silently crossing the boundary as opaque JSON.
-/
open Lean Meta
open Cohesive.Portable
open Cohesive.Portable.IR

private def names : List Name :=
  [``Ref, ``DefinitionKind, ``DefinitionRef, ``DefinitionPin,
   ``Capability, ``Wire.ArtifactEnvelope, ``Wire.Manifest,
   ``Wire.Kind, ``Wire.Layout, ``Cohesive.EnumSchema, ``Cohesive.Bounds,
   ``Cohesive.Refinement, ``Wire.Refinements, ``Wire.Entity, ``Wire.Reference,
   ``Wire.Domain, ``Wire.Read, ``Wire.Expr, ``Wire.Outputs, ``Wire.Emission,
   ``Wire.Selection, ``Wire.Tumbling, ``Wire.KeyedScan, ``Wire.ComputationSpec, ``Wire.ScanCheckpoint, ``Wire.ScanRequest, ``Wire.ScanResult,
   ``Wire.WindowUpdate, ``Wire.WindowResult,
   ``Wire.Body, ``Transition.Trigger, ``Wire.Substitution, ``Wire.Test, ``Wire.Rule,
   ``Wire.Validation, ``Cohesive.Catalog.Direction, ``Cohesive.Catalog.PageColumn, ``Cohesive.Catalog.Page,
   ``Wire.Relational.Mode, ``Wire.Relational.Measure, ``Wire.Relational.Node,
   ``Wire.MappingSource, ``Wire.MappingLookup, ``Wire.MappingChildren,
   ``Wire.PageError, ``Wire.PagePosition, ``Wire.HttpPage, ``Wire.RootedSpec,
   ``Wire.MigrationIdentity, ``Wire.SchemaMapping, ``Wire.MigrationSpec, ``Wire.MigrationPin, ``Wire.MigrationStatus,
   ``Wire.RootedBackfill, ``Wire.UpdateSpec,
   ``Wire.Relational.QuerySpec, ``Isolation, ``Concurrency, ``Process.WorkflowDurability, ``Repository, ``Application.SubjectCondition, ``Wire.SharedState, ``Wire.OperationSpec,
   ``Application.Method, ``Application.Status, ``Application.RequestBody, ``ErrorBody, ``Application.AdmissionPolicy,
   ``Traversal, ``Selector, ``Application.ViewPolicy, ``Application.ServiceCall, ``Application.ServiceDefinition, ``Wire.Endpoint, ``Wire.ModuleSpec, ``Wire.ApplicationSpec, ``Wire.ApplicationPayload]

-- The native process reader shares the policy catalog with standalone
-- schedules. The browser profile still excludes workflows entirely.
private def processNames : List Name :=
  [``Process.Binding, ``Process.ValuePath, ``Process.Continuation, ``Process.WorkLimits,
   ``Process.HandlerMode, ``Process.JoinMode, ``Process.JoinFailure, ``Process.Remaining, ``Process.Arbitration,
   ``Process.Winners, ``Process.JoinPolicy, ``Process.ReadPolicy, ``Process.Trigger,
   ``Process.Compensation, ``Process.Outcome, ``Process.Disposition, ``Process.MissingTarget,
   ``Process.Response, ``Process.AwaitSource, ``Process.Clause, ``Process.AwaitPolicy, ``Process.Purpose,
   ``Process.Ownership, ``Process.ChildMapping, ``Process.Child, ``Process.PartitionFailure, ``Process.Partitions,
   ``Process.RowOp, ``Process.RowSelection, ``Process.BoundOperand, ``Process.PolicyValue, ``Process.LoopState, ``Process.Recurrence, ``Process.ScheduledBranch, ``Process.ForkJob, ``Process.ProjectedJob, ``Process.ReceiptGroup, ``Process.Effect,
   ``Process.Recovery, ``Workflow.Iteration, ``Process.ExchangePort, ``Wire.Program.Arg, ``Wire.Program.Task,
   ``Wire.Program.Branch, ``Wire.Program.Join, ``Wire.Program.Flow, ``Wire.Program.Process,
   ``Schedule.Observation, ``Schedule.Table, ``Schedule.EffectPolicy, ``Schedule.Idempotency,
   ``Schedule.EffectPolicies, ``Schedule.Spec,
   ``Settlement, ``Wire.RequestSchema, ``Wire.InteractionSpec]

-- The host consumes these types directly. The local filesystem profiles
-- are Unix only. Waits are also used by the native workflow planner.
private def journalNames : List Name :=
  [``Wire.Journal.SerialObservation, ``Wire.Journal.Action, ``Wire.Journal.Record, ``Wire.Journal.ScheduleDelivery,
   ``Wire.Journal.ScheduleJournal, ``Wire.Journal.Wait, ``Process.WaitObservation,
   ``Wire.Journal.Start, ``Wire.Journal.Ticket, ``Wire.Journal.Delivery,
   ``Wire.Journal.Registration, ``Wire.Journal.ChildRequest, ``Wire.Journal.ChildStep,
   ``Wire.Journal.Reply, ``Wire.Journal.Resolution, ``Wire.Journal.Event,
   ``Wire.Journal.Cursor, ``Wire.Journal.Change, ``Wire.Journal.Checkpoint, ``Wire.Journal.History,
   ``Wire.Journal.Pending, ``Wire.Journal.ScheduleStatus, ``Wire.Journal.ResumeTarget,
   ``Wire.Journal.ChildResult, ``Wire.Journal.ChildStatus, ``Wire.Journal.Compaction, ``Wire.Journal.ParentStatus]

-- Placement is available offline, including in the portable planner.
private def placementNames : List Name :=
  [``Wire.Placement.ReverseStorage, ``Wire.Placement.OwnerDelivery, ``Wire.Placement.Dependencies,
   ``Wire.Placement.RootedTable, ``Wire.Placement.RootedSqlite,
   ``Wire.Placement.Method, ``Wire.Placement.Feature, ``Wire.Placement.Candidate,
   ``Wire.Placement.Accumulator, ``Wire.Placement.Correlation, ``Wire.Placement.ResultEncoding,
   ``Wire.Placement.Limits, ``Wire.Placement.Policy, ``Wire.Placement.Consistency,
   ``Wire.Placement.Guarantee, ``Wire.Placement.Encoding, ``Wire.Placement.Column,
   ``Wire.Placement.Ordinal, ``Wire.Placement.PageAccess, ``Wire.Placement.PageIndex,
   ``Wire.Placement.PageInput, ``Wire.Placement.Table, ``Wire.Placement.Reader,
   ``Wire.Placement.Adapter, ``Wire.Placement.Binding, ``Wire.Placement.Deployment,
   ``Wire.Placement.Parameter, ``Wire.Placement.AggregateContract, ``Wire.Placement.Statement,
   ``Wire.Placement.Action, ``Wire.Placement.Stage, ``Wire.Placement.Decision,
   ``Wire.Placement.Location, ``Wire.Placement.Demand, ``Wire.Placement.Requirement,
   ``Wire.Placement.RejectionCode, ``Wire.Placement.Rejection, ``Wire.Placement.Manifest]

-- Native dispatch, portable evaluation and the browser ABI share payload
-- schemas. Generate only the envelopes each profile can consume.
private def dispatchNames : List Name :=
  [``Wire.Runtime.AdapterProfile, ``Wire.Runtime.AdapterSelection,
   ``Wire.Runtime.Message, ``Wire.Runtime.LineReply, ``Wire.Runtime.ProblemCode, ``Wire.Runtime.Problem,
   ``Wire.Runtime.Created, ``Wire.Runtime.CommandResult, ``Wire.Runtime.Rejection,
   ``Wire.Runtime.WorkflowResult, ``Wire.Runtime.QueryRequest, ``Wire.Runtime.RootedChange,
   ``Wire.Runtime.RootedImpact, ``Wire.Runtime.SyncPage, ``Wire.Runtime.SyncReplay,
   ``Wire.Runtime.SyncStep, ``Wire.Runtime.SyncResult]

private def browserNames : List Name := [``Wire.Runtime.Preview, ``Wire.Runtime.Validated,
    ``Wire.Runtime.Delta, ``Wire.Runtime.SlotKind, ``Wire.Runtime.PreviewLayout]

private def pageNames : List Name :=
  [``Wire.Runtime.PageInfo, ``Wire.Runtime.CursorPage, ``Wire.Runtime.RootedCheckpoint,
   ``Wire.Runtime.RootedStatus, ``Wire.Runtime.SourceSettlement, ``Wire.Runtime.MaintenanceGraph,
   ``Wire.Runtime.Subscription, ``Wire.Runtime.PublicationGuarantee,
   ``Wire.Runtime.PublicationCapabilities, ``Wire.Runtime.PublicationBinding, ``Wire.Runtime.SubscriptionStore,
   ``Wire.Runtime.FeedGuarantee, ``Wire.Runtime.FeedRequirements, ``Wire.Runtime.FeedDelivery,
   ``Wire.Runtime.FeedCapabilities,
   ``Cohesive.Postgres.LogicalReplication, ``Wire.Runtime.FeedPlacement, ``Wire.Runtime.ChangeFeedBinding,
   ``Wire.Runtime.SubscriptionSource, ``Wire.Runtime.ChangeFeedCursor,
   ``Wire.Runtime.SubscriptionPlacement, ``Wire.Runtime.SubscriptionDeployment,
   ``Wire.Runtime.SubscriptionState]

private def runtimeNames : List Name := dispatchNames ++ browserNames ++ pageNames ++
  [``Wire.Runtime.InputCode, ``Wire.Runtime.IssueCode, ``Wire.Runtime.Issue, ``Wire.Runtime.Issues, ``Wire.Runtime.NamedEvent, ``Wire.Runtime.Address, ``Wire.Runtime.Decision,
   ``Wire.Runtime.Snapshot, ``Cohesive.Catalog.QueryError,
   ``Wire.Runtime.QueryFailure, ``Wire.Runtime.QueryResult, ``Wire.Runtime.Observed, ``Wire.Runtime.Simulation]

private def realizationNames : List Name :=
  [``Cohesive.Realization.Feature, ``Cohesive.Realization.Offer, ``Cohesive.Realization.Binding,
   ``Cohesive.Realization.Rejection, ``Cohesive.Realization.HttpSpec]

private def infraNames : List Name :=
  [``Cohesive.Storage.IndexSample, ``Cohesive.Storage.IndexObservation, ``Cohesive.Storage.IndexEstimate,
   ``Cohesive.Storage.IndexUse, ``Cohesive.Storage.IndexRecommendation, ``Cohesive.Storage.IndexAdvice,
   ``Cohesive.Storage.ImportUnit, ``Cohesive.Storage.ImportScope, ``Cohesive.Storage.ImportCall, ``Cohesive.Storage.ImportMode, ``Cohesive.Storage.ImportField, ``Cohesive.Storage.ImportPlan,
   ``Cohesive.Storage.Component, ``Cohesive.Realization.Cosmos, ``Cohesive.Infra.Resource, ``Cohesive.Infra.ScaledRead, ``Cohesive.Infra.ReadTable, ``Cohesive.Infra.PageSourceGuarantee, ``Cohesive.Infra.Placement,
   ``Cohesive.Infra.Obligation, ``Cohesive.Infra.Strategy, ``Cohesive.Infra.Witness,
   ``Cohesive.Infra.ItemRule, ``Cohesive.Infra.Check, ``Cohesive.Infra.Rule, ``Cohesive.Infra.Decision,
   ``Cohesive.Infra.Durability, ``Cohesive.Infra.Postgres,
   ``Cohesive.Infra.EntityExecution, ``Cohesive.Infra.ProcessExecution,
   ``Cohesive.Infra.AcceptAdmissionLoss, ``Cohesive.Infra.Admission,
   ``Cohesive.Storage.Freshness, ``Cohesive.Storage.Maintenance, ``Cohesive.Infra.PublicationPlan, ``Cohesive.Infra.MaterializedTable,
   ``Cohesive.Infra.LookupPlan, ``Cohesive.Portable.IR.Application.GroupPolicy, ``Cohesive.Portable.IR.Application.Correction, ``Cohesive.Infra.MaterializedGet, ``Cohesive.Infra.BackfillPlan, ``Cohesive.Infra.BatchRate, ``Cohesive.Infra.BatchState, ``Cohesive.Infra.BatchStatus,
   ``KeyedResult, ``KeyedPlan, ``Cohesive.Infra.KeyedSpec, ``Cohesive.Infra.PagePublication, ``Cohesive.Storage.ChangeImage, ``Cohesive.Storage.ChangeColumn,
   ``Cohesive.Storage.UpdateProjection, ``Cohesive.Storage.Stream, ``Cohesive.Storage.StreamView, ``Cohesive.Infra.StreamStore,
   ``Cohesive.Infra.PageInbox, ``Cohesive.Infra.Outbox, ``Cohesive.Infra.SourceBinding,
   ``Flow.Delivery, ``Flow.Ordering, ``Flow.Recovery, ``Flow.Settlement, ``Flow.Requirements,
   ``Cohesive.Channel.Facility, ``Cohesive.Channel.Variant, ``Cohesive.Infra.FlowExecution,
   ``Cohesive.Protocol.WaitRoute, ``Cohesive.Protocol.ReactionPlan, ``Cohesive.Protocol.ParticipantPlan, ``Cohesive.Infra.FlowRealization, ``Cohesive.Infra.FlowPlan, ``Cohesive.Infra.IncrementalPages, ``Cohesive.Infra.Infrastructure, ``Cohesive.Infra.PageSpec, ``Cohesive.Infra.DeploymentSpec, ``Cohesive.Infra.Gap]

open Cohesive.Protocol Cohesive.Protocol.Conversation in
private def conversationNames : List Name :=
  [``Next, ``Phase, ``LocalStep, ``Participant, ``Direction, ``MailboxBinding, ``Deployment,
   ``Ticket, ``ReplyRoute, ``Cohesive.Protocol.Conversation.Message, ``Input, ``Observation, ``Rejection, ``JournalRecord, ``Status, ``View,
   ``Intent, ``SyncRequest, ``SyncReply, ``Mailbox, ``ExchangeLimits, ``LoopbackHttp, ``ExternalParticipant]

private def nativeName (n : Name) := processNames.contains n || journalNames.contains n || conversationNames.contains n

private def rustName (n : Name) : String :=
  if n == ``Ref then "Target"
  else if n == ``Wire.Layout then "Shape"
  else n.getString!

-- The decision projection borrows the row, emissions, links and outcome
-- independently. Other declarations use at most the first two parameters.
private def parameters := #["F", "S", "L", "T", "K"]

private partial def rustType (e : Expr) (params : Array Expr := #[]) : MetaM String := do
  for param in params, label in parameters do
    if e == param then return label
  if e.isConstOf ``String || e.isConstOf ``Schedule.Phase then return "String"
  if e.isConstOf ``Process.Ref then return "Target"
  if e.isConstOf ``Bool then return "bool"
  -- Process.Computation erases the Lean scalar index using Wire.expression.
  if e.isConstOf ``Process.Computation then return "Expr<BoundOperand>"
  if e.isAppOfArity ``Process.RowTerm 1 then return "Expr<Vec<String>>"
  if e.isConstOf ``Wire.Program.Arguments then return "std::collections::BTreeMap<String, Arg>"
  if e.isAppOfArity ``Option 1 then return "Option<" ++ (← rustType e.appArg! params) ++ ">"
  if e.isConstOf ``Wire.Placement.RootedTable then return "crate::plan::codec::placement::RootedTable"
  if e.isConstOf ``Wire.Placement.Dependencies then return "placement::Dependencies"
  if e.isConstOf ``Wire.Placement.RootedSqlite then return "placement::RootedSqlite"
  if e.isConstOf ``Wire.Placement.QueryPins then return "super::QueryPins"
  if e.isConstOf ``Wire.Journal.Index || e.isConstOf ``Wire.Placement.Size then return "usize"
  if e.isAppOfArity ``Wire.Placement.ById 1 then
    return "std::collections::BTreeMap<String, " ++ (← rustType e.appArg! params) ++ ">"
  if e.isConstOf ``Wire.Journal.Object || e.isConstOf ``Wire.Runtime.Object then return "Object"
  if e.isConstOf ``Wire.Journal.ReplyLayout then return "super::Shape"
  if e.isConstOf ``Wire.Runtime.Payload then return "serde_json::Value"
  if e.isConstOf ``Nat then return "u64"
  if e.isConstOf ``Int then return "i64"
  -- Value only deserializes the three scalar cases. Row-only variants are skipped.
  if e.isConstOf ``Wire.Literal then return "crate::plan::model::Value"
  if e.isConstOf ``Wire.RowValue then return "super::model::Object"
  if e.isAppOfArity ``List 1 || e.isAppOfArity ``Array 1 then
    return "Vec<" ++ (← rustType e.appArg! params) ++ ">"
  if e.isAppOfArity ``Prod 2 then
    return "(" ++ (← rustType e.appFn!.appArg! params) ++ ", " ++ (← rustType e.appArg! params) ++ ")"
  if let .const n _ := e.getAppFn then
    if names.contains n || nativeName n || placementNames.contains n || runtimeNames.contains n ||
        infraNames.contains n || realizationNames.contains n then
      let args ← e.getAppArgs.mapM fun arg => rustType arg params
      if args.isEmpty then return rustName n
      return rustName n ++ "<" ++ String.intercalate ", " args.toList ++ ">"
  throwError "unsupported Rust codec field {e}"

private def derives (n : Name) : String :=
  let extra :=
    if [``Capability, ``DefinitionKind, ``Schedule.Observation,
        ``Cohesive.Catalog.Direction, ``Wire.Placement.Guarantee, ``Wire.Placement.Feature].contains n then "Clone, Copy, PartialOrd, Ord, "
    else if [``Application.ServiceCall, ``Wire.Runtime.PublicationGuarantee, ``Wire.Runtime.FeedGuarantee, ``Ref, ``DefinitionRef, ``DefinitionPin, ``Cohesive.Storage.IndexUse].contains n then "Clone, PartialOrd, Ord, "
    else if [``Wire.Refinements, ``Wire.Validation, ``Wire.Runtime.Issues,
        ``Wire.Runtime.Observed, ``Wire.Journal.ParentStatus].contains n then "Default, "
    else if [``Process.HandlerMode, ``Cohesive.Infra.Check, ``Isolation, ``Repository, ``Wire.Runtime.ProblemCode, ``Wire.Runtime.InputCode,
        ``Wire.Placement.Limits, ``Wire.Placement.Decision].contains n then "Clone, Copy, "
    else if [``Wire.Runtime.FeedRequirements, ``Process.RowOp, ``Process.RowSelection, ``Process.BoundOperand, ``Wire.Journal.Wait, ``Process.WaitObservation, ``Wire.Journal.Start, ``Wire.Journal.Ticket,
        ``Wire.Journal.ChildRequest, ``Wire.Journal.ChildStep, ``Wire.Journal.Delivery].contains n then "Clone, "
    else if (conversationNames.contains n && n != ``Cohesive.Protocol.Conversation.Deployment &&
        n != ``Cohesive.Protocol.Conversation.MailboxBinding && n != ``Cohesive.Protocol.Conversation.ExternalParticipant) ||
        realizationNames.contains n || infraNames.contains n || [``Traversal, ``Selector, ``Application.ViewPolicy, ``Wire.Selection, ``Wire.Tumbling, ``Wire.KeyedScan, ``Wire.ComputationSpec, ``Wire.Kind, ``Wire.Layout, ``Wire.SharedState, ``Wire.Domain,
        ``Wire.Entity, ``Wire.Reference, ``Wire.Read, ``Wire.Expr, ``Cohesive.EnumSchema].contains n then "Clone, "
    else ""
  "#[derive(" ++ extra ++ "Debug, PartialEq, Eq, Deserialize, Serialize)]\n"

private def snake (key : String) : String :=
  String.ofList <| key.toList.flatMap fun c => if c.isUpper then ['_', c.toLower] else [c]

-- These structures use positional arrays on the wire, with proof fields erased.
private def positional (n : Name) :=
  [``Wire.Substitution, ``Application.Status, ``Wire.Journal.Reply, ``Wire.Runtime.Preview].contains n

-- Lean encodes fields ending in ? by omission. All other Option fields
-- normally use explicit null. Only live schedule offers may omit a
-- revision or refusal receipt. Stored records also have a canonical byte check.
private def member (owner : Name) (name : Name) (ty : String) (vis : String) : String := Id.run do
  let key := (name.getString!.dropEndWhile (· == '?')).copy
  let ident := if key == "type" then "r#type" else snake key
  let mut attrs := ""
  if ident != key then attrs := "#[serde(rename = \"" ++ key ++ "\")]\n"
  if owner == ``Wire.Placement.Stage && key == "action" ||
      owner == ``Wire.Placement.Requirement && key == "demand" then
    attrs := attrs ++ "#[serde(flatten)]\n"
  let requiredNullable := (journalNames.contains owner || placementNames.contains owner ||
      owner == ``Application.ViewPolicy || owner == ``Wire.Runtime.PageInfo) &&
    ty.startsWith "Option<" && !name.getString!.endsWith "?" && owner != ``Wire.Journal.Action &&
    owner != ``Wire.Journal.ScheduleDelivery
  if requiredNullable ||
      owner == ``Process.Continuation && key == "output" ||
      owner == ``Process.AwaitSource && (key == "guard" || key == "obligation") then
    attrs := attrs ++ "#[serde(deserialize_with = \"Option::deserialize\")]\n"
  -- Retain admission of previously pinned scheduler artifacts.
  if owner == ``Schedule.Spec && key == "effects" then
    attrs := attrs ++ "#[serde(alias = \"activities\")]\n"
  if owner == ``Wire.Placement.Binding && key == "transfer" then
    attrs := attrs ++ "#[serde(default)]\n"
  else if owner == ``Wire.Placement.Table && key == "allowPartitionDriver" then
    attrs := attrs ++ "#[serde(default, skip_serializing_if = \"std::ops::Not::not\")]\n"
  else if name.getString!.endsWith "?" then
    attrs := attrs ++ "#[serde(default, skip_serializing_if = \"Option::is_none\", " ++
      "deserialize_with = \"crate::plan::model::present\")]\n"
  let label := if positional owner then "" else ident ++ ": "
  return attrs ++ vis ++ label ++ ty ++ ","

-- Public adapter contracts carry the Lean documentation into Rust.
private def exposed (n : Name) := [``Cohesive.Infra.PageSourceGuarantee, ``Wire.Runtime.ChangeFeedCursor, ``Wire.Runtime.RootedChange].contains n

private def rustDoc (env : Environment) (n : Name) : MetaM String := do
  let some doc ← findDocString? env n | throwError "missing public adapter documentation for {n}"
  return "#[doc = " ++ reprStr doc.trimAscii.toString ++ "]\n"

private def recordFields (env : Environment) (info : InductiveVal) : MetaM (Array String) := do
  let mut lines := #[]
  -- Match the flattened field order of Lean's derived ToJson. Resolve
  -- inherited projections on their declaring record, before Serde decoding.
  for field in getStructureFieldsFlattened env info.name (includeSubobjectFields := false) do
    let some owner := findField? env info.name field | throwError "unknown field {info.name}.{field}"
    let proj ← getConstInfo (owner ++ field)
    if owner != info.name && (info.numParams != 0 || (← getConstInfoInduct owner).numParams != 0) then
      throwError "unsupported parameterized parent {owner} for {info.name}"
    -- Stop after the type parameters and the record. A function-valued
    -- field must reach rustType intact and be rejected.
    let some ty ← forallBoundedTelescope proj.type (some (info.numParams + 1)) (fun xs type => do
      if ← isProp type then return none
      -- Deployment evidence is normalized before hashing. Index prefixes
      -- retain their inner order. Omitted grants are explicit denials.
      if owner == ``Wire.Placement.Binding && [`indexes, `guarantees, `transfer?].contains field ||
          owner == ``Wire.Placement.PageAccess then
        let list := if type.isAppOfArity ``Option 1 then type.appArg! else type
        if list.isAppOfArity ``List 1 then
          return some ("std::collections::BTreeSet<" ++ (← rustType list.appArg!) ++ ">")
      if owner == ``Wire.Placement.Table && field == `allowPartitionDriver? &&
          type.isAppOfArity ``Option 1 && type.appArg!.isConstOf ``Bool then return some "bool"
      -- Ordinary messages keep the envelope compact. Allocate only for replies.
      if owner == ``Cohesive.Protocol.Conversation.Message && [`replyTo?, `inReplyTo?].contains field &&
          type.isAppOfArity ``Option 1 then
        return some ("Option<Box<" ++ (← rustType type.appArg!) ++ ">>")
      -- Only captured query rows and a materialized call payload are
      -- dynamically shaped. The linked operation validates both on replay.
      if owner == ``Wire.Journal.Registration && field == `rows &&
          type.isAppOfArity ``List 1 && type.appArg!.isConstOf ``Json then
        return some "Vec<serde_json::Value>"
      if (owner == ``Wire.Journal.ChildRequest && field == `input ||
          owner == ``Cohesive.Protocol.Conversation.Message && field == `payload) && type.isConstOf ``Json then
        return some "serde_json::Value"
      if owner == ``Wire.CommandFields && field == `version && type.isConstOf ``Nat then
        return some "u32"
      if (owner == ``Wire.Runtime.LineReply && field == `status ||
          owner == ``Application.Status && field == `code) && type.isConstOf ``Nat then
        return some "u16"
      if owner == ``Wire.Runtime.Observed && type.isConstOf ``Nat then
        return some "usize"
      -- General effects have signed priorities. Keep the entire u64
      -- priority interval previously accepted for durable child waits.
      if info.name == ``Process.Clause && field == `priority && type.isConstOf ``Int then
        return some "i128"
      -- Input Shape deliberately excludes inferred optional fields.
      -- Compare the complete claim with the inferred output at admission.
      if info.name == ``Wire.Relational.QuerySpec && field == `result && type.isConstOf ``Wire.Layout then
        return some "serde_json::Value"
      return some (← rustType type (xs.extract 0 info.numParams))) | continue
    -- The host retains import metadata for inspection. Only the planner
    -- needs access to its unbound expressions and source layout.
    if exposed info.name then
      lines := lines.push (← rustDoc env (owner ++ field))
    let vis := if exposed info.name then "pub " else if conversationNames.contains info.name || journalNames.contains info.name || runtimeNames.contains info.name ||
        (infraNames.contains info.name && info.name != ``Cohesive.Storage.ImportPlan &&
          !(info.name == ``Cohesive.Infra.PublicationPlan && field == `query)) ||
        info.name == ``Wire.HttpPage || info.name == ``Wire.PageError ||
        realizationNames.contains info.name then "pub(crate) " else "pub(in crate::plan) "
    lines := lines.push (member info.name field ty vis)
  return lines

private def operand (parent ctor : Name) (ty result : Expr) (params : Array Expr) : MetaM String := do
  if ty.isAppOfArity ``optParam 2 then return ← rustType ty.appFn!.appArg! params
  if ty == result then return "Box<Self>"
  if ty.isConstOf ``Process.Partitions then return "Box<Partitions>"
  if parent == ``Wire.Program.Flow then
    let param := params[0]?
    if some ty == param then return "Box<Self>"
    if ty.isAppOfArity ``Wire.Program.Join 1 && some ty.appArg! == param then
      return "Box<Join<Self>>"
  if (parent == ``Wire.Program.Arg || parent == ``Application.RequestBody) && ty.isConstOf ``Json then return "serde_json::Value"
  if (parent == ``Cohesive.Catalog.QueryError || parent == ``Wire.Runtime.QueryFailure) &&
      ty.isConstOf ``Nat then return "usize"
  if parent == ``Workflow.Iteration && ty.isConstOf ``Nat then return "std::num::NonZeroU32"
  if [``Cohesive.Bounds.length, ``Wire.Test.length, ``Wire.Test.count].contains ctor &&
      ty.isConstOf ``Nat then return "u32"
  if ty.isConstOf ``Wire.Runtime.PublicationBinding then return "Box<PublicationBinding>"
  if parent == ``Wire.Runtime.MaintenanceGraph && ty.isConstOf ``Wire.RootedSpec then return "Box<RootedSpec>"
  if parent == ``Wire.Kind && (← isDefEq ty (mkConst ``Wire.Layout)) then return "Box<Shape>"
  -- A stream references the contract already linked from a command or rooted mapping.
  if parent == ``Cohesive.Storage.Stream &&
      (ty.isConstOf ``Cohesive.EventContract || ty.isConstOf ``Cohesive.Storage.ChangeInput) then return "Target"
  return ← rustType ty params

-- Retain exact persisted tags while avoiding repeated policy names in Rust.
private def variantName (parent : Name) (tag : String) : String :=
  if parent == ``Capability then String.join ((tag.splitOn "-").map String.capitalize) else
  let name := tag.capitalize
  if parent == ``Process.Remaining then (name.dropSuffix "Remaining").copy
  else if parent == ``Process.Disposition then (name.dropSuffix "Disposition").copy
  else if parent == ``Process.Arbitration then name.replace "ThenBranchIdentity" "ThenId"
  else name

private def variantPayload (parent ctor : Name) (visibility : String := "") : MetaM String := do
  let c ← getConstInfoCtor ctor
  forallTelescope c.type fun xs result => do
    let params := xs.extract 0 c.numParams
    let mut args := #[]
    for arg in xs[c.numParams:] do
      let ty ← inferType arg
      if ← isProp ty then continue
      let key := (← arg.fvarId!.getDecl).userName
      args := args.push (key, ← operand parent ctor ty result params)
    if args.isEmpty then return ""
    -- Match Lean's derived ToJson distinction between named constructor
    -- arguments and positional operands. Schema variants predate deriving.
    if (nativeName parent || placementNames.contains parent || parent == ``Cohesive.Protocol.WaitRoute) && args.all (fun a => !a.1.hasMacroScopes) then
      let fields := args.toList.map fun (key, ty) => member parent key ty visibility
      return " {\n" ++ String.intercalate "\n" fields ++ "\n}"
    return "(" ++ String.intercalate ", " (args.toList.map Prod.snd) ++ ")"

-- The scheduler and workflow interpreter use the same named recurrence
-- payload. Box it in both readers to keep the expression trees off the stack.
private def variant (parent ctor : Name) : MetaM String := do
  let payload ← if ctor == ``Process.Effect.repeatAcrossActivation then
      pure "(Box<Repeat>)"
    else variantPayload parent ctor
  let tag :=
    if ctor == ``Transition.Trigger.nullValue then Wire.triggerTag .nullValue
    else if ctor == ``Transition.Trigger.missing then Wire.triggerTag .missing
    else ctor.getString!
  let outputOnly := ctor == ``Wire.Kind.optional
  let attr := if outputOnly then ", skip_deserializing" else ""
  let annotation :=
    -- Only the semantic arm delegates to the catalog's existing tagged
    -- union. The work limit must remain an object with one named member.
    if ctor == ``Wire.Runtime.QueryFailure.semantic || ctor == ``Process.BoundOperand.value then "#[serde(untagged)]\n"
    else if parent == ``Wire.Emission || parent == ``Wire.Runtime.IssueCode then ""
    else if parent == ``Wire.Test && ctor == ``Cohesive.Bounds.range then "#[serde(skip)]\n"
    else "#[serde(rename = \"" ++ tag ++ "\"" ++ attr ++ ")]\n"
  return annotation ++ variantName parent tag ++ payload ++ ","

-- Serde's default external enum representation also admits {"http":null}.
-- Closed vocabularies must always be plain strings.
private def tokenReader (parent : Name) (ctors : List Name) : MetaM String := do
  let mut cases := #[]
  for ctor in ctors do
    unless (← getConstInfoCtor ctor).numFields == 0 do
      throwError "{ctor} must be a plain token"
    let tag := ctor.getString!
    cases := cases.push (reprStr tag ++ " => Ok(Self::" ++ variantName parent tag ++ "),")
  let label := if parent == ``Capability then "capability profile" else rustName parent
  let guard := if pageNames.contains parent then "#[cfg(feature = \"databases\")]\n"
    else if dispatchNames.contains parent then "#[cfg(feature = \"host\")]\n" else ""
  return guard ++ "impl TryFrom<String> for " ++ rustName parent ++ " {\n" ++
    "type Error = String;\nfn try_from(token: String) -> Result<Self, String> {\n" ++
    "match token.as_str() {\n" ++ String.intercalate "\n" cases.toList ++
    "\n_ => Err(format!(\"unsupported " ++ label ++ " token '{token}'\")),\n}\n}\n}\n"

private def declaration (n : Name) : MetaM String := do
  let env ← getEnv
  if n == ``Wire.Layout then
    let .defnInfo d ← getConstInfo n | throwError "expected layout alias"
    return derives n ++ "#[serde(transparent)]\npub(crate) struct " ++ rustName n ++
      "(pub(in crate::plan) " ++ (← rustType d.value) ++ ");\n"
  let info ← getConstInfoInduct n
  if info.numParams > parameters.size || info.numIndices != 0 then
    throwError "unsupported codec parameters for {n}"
  forallBoundedTelescope info.type (some info.numParams) fun xs _ => do
    for x in xs do
      -- Reduce optParam on source defaults before checking the wire type parameter.
      if (← whnf (← inferType x)) != mkSort Level.one then throwError "expected a type parameter for {n}"
  let name := rustName n ++ (if info.numParams == 0 || n == ``Wire.Program.Flow then "" else
    "<" ++ String.intercalate ", " (parameters.take info.numParams).toList ++ ">")
  if isStructure env n then
    let fields := String.intercalate "\n" (← recordFields env info).toList
    if positional n then
      return derives n ++ "pub(crate) struct " ++ name ++ "(\n" ++ fields ++ "\n);\n"
    -- Specify bounds on generic records explicitly. Serde cannot infer
    -- Deserialize through 'present' and otherwise requires Default on the
    -- query type even though only the optional catalog defaults to None.
    let bounds := (parameters.take info.numParams).toList.map fun p => p ++ ": Deserialize<'de>"
    let attr := if bounds.isEmpty then "" else
      "#[serde(bound(deserialize = \"" ++ String.intercalate ", " bounds ++ "\"))]\n"
    -- Serde delegates remaining keys to the internally tagged enum.
    let strict := if [``Wire.Placement.Stage, ``Wire.Placement.Requirement].contains n then ""
      else "#[serde(deny_unknown_fields)]\n"
    let doc ← if exposed n then rustDoc env n else pure ""
    let vis := if exposed n then "pub " else "pub(crate) "
    return doc ++ derives n ++ attr ++ strict ++ vis ++ "struct " ++ name ++ " {\n" ++
      fields ++ "\n}\n"
  -- Preserve untagged precedence and the v4 guarantee ordering. Feature
  -- sets and definition kinds use lexical wire order.
  let mut ctors := if [``Wire.Emission, ``Wire.Runtime.QueryFailure, ``Wire.Runtime.IssueCode,
      ``Wire.Placement.Guarantee, ``Wire.Runtime.FeedGuarantee,
      ``Wire.Runtime.PublicationGuarantee].contains n then info.ctors else
    info.ctors.mergeSort (fun a b => a.getString! ≤ b.getString!)
  -- Prepared rules also carry catalog ranges. Reuse that constructor and
  -- exclude it from both directions of the command codec.
  if n == ``Wire.Test then ctors := ctors ++ [``Cohesive.Bounds.range]
  -- Derive supported scheduler instructions from Effect. Each interpreter
  -- checks its own subset before admission.
  if n == ``Wire.Program.Flow then
    ctors := ctors ++ [``Process.Effect.join, ``Process.Effect.completeRecord, ``Process.Effect.invokeOwned, ``Process.Effect.forkOwned, ``Process.Effect.forkProjected, ``Process.Effect.compensationScope, ``Process.Effect.forEachPartition, ``Process.Effect.repeatAcrossActivation, ``Process.Effect.durableCut, ``Process.Effect.timer, ``Process.Effect.awaitMatch,
      ``Process.Effect.request, ``Process.Effect.exchange, ``Process.Effect.emitEvent, ``Process.Effect.reply, ``Process.Effect.sendSignal]
  if n == ``Capability && ctors != info.ctors then
    throwError "declare capabilities in wire token order"
  -- Pure placement enums are always string tokens. Discover them from the
  -- reflected constructors so adding a new enum cannot bypass strict decoding.
  let token ← if placementNames.contains n then
      ctors.allM fun ctor => do return (← getConstInfoCtor ctor).numFields == 0
    else pure ([``Capability, ``Traversal, ``Concurrency, ``Isolation, ``Process.WorkflowDurability, ``Process.Recovery,
      ``Wire.Runtime.ProblemCode, ``Wire.Runtime.InputCode, ``Wire.Runtime.PublicationGuarantee].contains n)
  let tagged := fun key => "#[serde(deny_unknown_fields, tag = " ++ reprStr key ++ ")]\n"
  let attr := if token then "#[serde(try_from = \"String\")]\n"
    else if n == ``Wire.Placement.Adapter then tagged Wire.Placement.profileTag
    else if n == ``Wire.Placement.Action then tagged Wire.Placement.operationTag
    else if n == ``Wire.Placement.Demand then tagged Wire.Placement.operatorTag
    else if n == ``Wire.Emission || n == ``Wire.Runtime.IssueCode then "#[serde(untagged)]\n"
    else if n == ``Wire.Journal.Pending then "#[serde(untagged, deny_unknown_fields)]\n"
    else if nativeName n then "#[serde(deny_unknown_fields)]\n" else ""
  let reader ← if token then tokenReader n ctors else pure ""
  let vis := if exposed n then "pub" else if n == ``Cohesive.Storage.ImportField then "pub(in crate::plan)" else "pub(crate)"
  let doc ← if exposed n then rustDoc env n else pure ""
  let cases ← ctors.mapM fun ctor => do
    let description ← if exposed n then rustDoc env ctor else pure ""
    return description ++ (← variant n ctor)
  return doc ++ derives n ++ attr ++ vis ++ " enum " ++ name ++ " {\n" ++
    String.intercalate "\n" cases ++ "\n}\n" ++ reader

-- Frame syntax and bounds cross the same generation boundary as JSON fields.
private def frameConstants : String :=
  "pub(super) const WINDOW_PROFILE: &str = " ++ reprStr Wire.windowProfile ++ ";\n" ++
  "pub(super) const KEYED_PROFILE: &str = " ++ reprStr Wire.keyedProfile ++ ";\n" ++
  "pub(super) const COMPUTATION_PROFILE: &str = " ++ reprStr Wire.computationProfile ++ ";\n" ++
  "/// Interpreter profile requested from Lean for framed publication.\n" ++
  "pub const APPLICATION_PROFILE: &str = " ++ reprStr Wire.Frame.language ++ ";\n" ++
  "pub(super) const FRAME_MAGIC: &str = " ++ reprStr Wire.Frame.magic ++ ";\n" ++
  "pub(super) const FRAME_FORMAT: &str = " ++ reprStr Wire.Frame.format ++ ";\n" ++
  "pub(super) const INDEX_SUFFIX: &str = " ++ reprStr Wire.Frame.indexSuffix ++ ";\n" ++
  "pub(super) const FRAME_LIMIT: usize = " ++ toString Wire.Frame.byteLimit ++ ";\n"

private def journalModule : MetaM String := do
  let declarations ← journalNames.mapM fun n => do
    let guard := if n == ``Wire.Journal.SerialObservation then "#[cfg(feature = \"databases\")]\n"
      else if [``Wire.Journal.Wait, ``Process.WaitObservation, ``Wire.Journal.Record,
        ``Wire.Journal.Action, ``Wire.Journal.Pending, ``Wire.Journal.ScheduleStatus].contains n then "" else "#[cfg(unix)]\n"
    return guard ++ (← declaration n)
  return "#[cfg(feature = \"host\")]\npub(crate) mod journal {\n" ++
    "use super::Target;\nuse crate::plan::Object;\nuse serde::{Deserialize, Serialize};\n" ++
    "#[cfg(feature = \"databases\")]\npub(crate) const SERIAL: &str = " ++ reprStr Wire.Journal.serialFormat ++ ";\n" ++
    "#[cfg(feature = \"databases\")]\npub(crate) const SCOPED: &str = " ++ reprStr Wire.Journal.scopedFormat ++ ";\n" ++
    "#[cfg(unix)]\npub(crate) const FORMAT: &str = " ++ reprStr Wire.Journal.originalFormat ++ ";\n" ++
    "#[cfg(unix)]\npub(crate) const COMPACTED: &str = " ++ reprStr Wire.Journal.compactedFormat ++ ";\n\n" ++
    String.intercalate "\n" declarations ++ "}\n"

-- Reduce the Lean status function for each reflected constructor. Keeping
-- this exhaustive prevents HTTP and JSON Lines from assigning different
-- statuses to the same failure. Validation codes remain open on Issue.
private def problemCodes : MetaM (List (String × Nat × String)) := do
  let problems ← getConstInfoInduct ``Wire.Runtime.ProblemCode
  problems.ctors.mapM fun ctor => do
    let reduceField := fun n => whnf (mkApp (mkConst n) (mkConst ctor))
    let some status ← getNatValue? (← reduceField ``Wire.Runtime.ProblemCode.status)
      | throwError "expected status for {ctor}"
    unless 400 ≤ status && status < 600 do throwError "invalid diagnostic status for {ctor}"
    let .lit (.strVal text) ← reduceField ``Wire.Runtime.ProblemCode.message
      | throwError "expected message for {ctor}"
    return (ctor.getString!, status, text)

private def diagnosticMappings : MetaM String := do
  let cases ← problemCodes
  let method := fun (name type : String) (value : Nat → String → String) =>
    let arms := cases.map fun (tag, status, text) =>
      "Self::" ++ tag.capitalize ++ " => " ++ value status text ++ ","
    "pub(crate) const fn " ++ name ++ "(self) -> " ++ type ++ " {\nmatch self {\n" ++
      String.intercalate "\n" arms ++ "\n}\n}\n"
  return "#[cfg(feature = \"host\")]\nimpl ProblemCode {\n" ++
    method "status" "u16" (fun status _ => toString status) ++
    method "message" "&'static str" (fun _ text => reprStr text) ++ "}\n"

-- The browser reads the same descriptor as the Rust encoder. Limit this
-- projection to the concrete, positional vocabulary of the private handshake.
private partial def browserType (type : Expr) : MetaM String := do
  if type.isConstOf ``Nat then return "number"
  if type.isConstOf ``Bool then return "boolean"
  if type.isConstOf ``String then return "string"
  if type.isConstOf ``Wire.Runtime.SlotKind then return "SlotKind"
  if type.isAppOfArity ``Option 1 then return (← browserType type.appArg!) ++ " | null"
  if type.isAppOfArity ``List 1 then return "Array<" ++ (← browserType type.appArg!) ++ ">"
  if type.isAppOfArity ``Prod 2 then
    return "[" ++ (← browserType type.appFn!.appArg!) ++ ", " ++ (← browserType type.appArg!) ++ "]"
  throwError "unsupported browser layout type {type}"

private def browserLayout : MetaM String := do
  let kinds ← getConstInfoInduct ``Wire.Runtime.SlotKind
  let arms ← kinds.ctors.mapM fun ctor => do
    let info ← getConstInfoCtor ctor
    if info.numFields == 0 then return reprStr ctor.getString!
    if info.numFields != 1 then throwError "unsupported layout constructor {ctor}"
    return "{ " ++ ctor.getString! ++ ": " ++ (← browserType info.type.bindingDomain!) ++ " }"
  let layout := ``Wire.Runtime.PreviewLayout
  let fields ← (getStructureFields (← getEnv) layout).toList.mapM fun field => do
    let proj ← getConstInfo (layout ++ field)
    return "  " ++ field.getString! ++ ": " ++ (← browserType proj.type.bindingBody!) ++ ";"
  return "type SlotKind = " ++ String.intercalate " | " arms ++ ";\n" ++
    "interface PreviewLayout {\n" ++ String.intercalate "\n" fields ++ "\n}\n"

/-- Embed the shared browser contracts for direct SDK consumers. -/
elab "browserContracts%" : term => do
  let cases ← liftMetaM problemCodes
  let layout ← liftMetaM browserLayout
  let entries := cases.map fun (tag, status, _) => "  " ++ tag ++ ": " ++ toString status ++ ","
  return toExpr ("// Generated by lean/Codegen/Codecs.lean --typescript\n" ++
    layout ++ "const previewVersion = " ++ toString Wire.Runtime.previewVersion ++ ";\n" ++
    "export const problemStatus = Object.freeze({\n" ++ String.intercalate "\n" entries ++
    "\n} as const);\nexport type ProblemCode = keyof typeof problemStatus;\n// End generated contracts\n")

-- Project the four graph shapes from the Lean demand function. Rust selects
-- the shape from the checked graph, never from a claim in the deployment.
private def publicationModule : MetaM String := do
  let guard := "#[cfg(feature = \"databases\")]\n"
  let constant := fun (name : String) (value : Json) =>
    guard ++ "pub(crate) const " ++ name ++ ": &str = " ++ reprStr value.compress ++ ";\n"
  let mut arms := ""
  for multiple in [false, true] do
    for feedback in [false, true] do
      let facts ← (Wire.Runtime.publicationNeeds multiple feedback).mapM fun fact => do
        let .str tag := toJson fact | throwError "expected a publication guarantee token"
        return "PublicationGuarantee::" ++ variantName ``Wire.Runtime.PublicationGuarantee tag
      arms := arms ++ s!"({multiple}, {feedback}) => &[" ++ String.intercalate ", " facts ++ "],\n"
  return constant "PUBLICATION_FAMILY" (toJson Cohesive.publicationFamily) ++
    constant "POSTGRES_PUBLICATION" (toJson Cohesive.Postgres.publication.profile) ++
    constant "SQLITE_PUBLICATION" (toJson Cohesive.SQLite.publication.profile) ++
    guard ++ "pub(crate) fn publication_needs(multiple:bool, feedback:bool) -> &'static [PublicationGuarantee] {\n" ++
    "match (multiple, feedback) {\n" ++ arms ++ "}\n}\n"

private def runtimeModule : MetaM String := do
  let decls ← runtimeNames.mapM fun n => do
    let guard := if dispatchNames.contains n then "#[cfg(feature = \"host\")]\n"
      else if pageNames.contains n then "#[cfg(feature = \"databases\")]\n"
      else if browserNames.contains n then "#[cfg(any(test, not(feature = \"host\")))]\n"
      else ""
    return guard ++ (← declaration n)
  return "pub(crate) mod runtime {\nuse serde::{Deserialize, Serialize};\n" ++
    "use crate::plan::Object;\n" ++
    "#[cfg(feature = \"databases\")]\nuse super::{RootedSpec, SchemaMapping};\n" ++
    "#[cfg(feature = \"host\")]\nuse super::Target;\n" ++
    (← publicationModule) ++
    "#[cfg(feature = \"databases\")]\npub(crate) const CHANGE_FEED_FAMILY: &str = " ++
      reprStr (toJson Cohesive.changeFeedFamily).compress ++ ";\n" ++
    "#[cfg(feature = \"databases\")]\npub(crate) const ROOTED_FEED_MINIMUM: &str = " ++
      reprStr (toJson Wire.Runtime.rootedFeedMinimum).compress ++ ";\n" ++
    "#[cfg(feature = \"databases\")]\npub(crate) const RETAINED_DELIVERY: &str = " ++
      reprStr (toJson Wire.Runtime.retainedDelivery).compress ++ ";\n" ++
    "#[cfg(feature = \"databases\")]\npub(crate) const PGOUTPUT_PROFILE: &str = " ++
      reprStr (toJson Cohesive.Postgres.pgoutput.profile).compress ++ ";\n" ++
    "#[cfg(any(feature = \"mongodb\", all(test, feature = \"databases\")))]\npub(crate) const MONGO_PROFILE: &str = " ++
      reprStr (toJson Cohesive.Mongo.stream.profile).compress ++ ";\n" ++
    "#[cfg(feature = \"host\")]\npub(crate) const REVISION_HEADER: &str = " ++
      reprStr Wire.Runtime.revisionHeader ++ ";\n" ++
    "#[cfg(feature = \"host\")]\npub(crate) const SYNC_LIMIT: usize = " ++ toString Wire.Runtime.syncLimit ++ ";\n" ++
    "#[cfg(any(test, not(feature = \"host\")))]\npub(crate) const PREVIEW_VERSION: u64 = " ++
      toString Wire.Runtime.previewVersion ++ ";\n" ++
    "pub(crate) const ISSUE_LIMIT: usize = " ++ toString Wire.Runtime.issueLimit ++ ";\n" ++
    -- Move complete result bags into the public JSON API without cloning every cell.
    "pub(crate) const ROWS: &str = " ++ reprStr (``Wire.Runtime.QueryResult.rows).getString! ++ ";\n\n" ++
    String.intercalate "\n" decls ++ (← diagnosticMappings) ++ "}\n"

-- The rule data travels with its reader. No external profile or evidence
-- supplied by a client can change which observations the host requires.
-- Generate the complete admission matrix from Lean. A provider contributes
-- observations only, never a second definition of the required guarantees.
private def pageRequirementsModule : MetaM String := do
  let mut arms := ""
  for pages in [false, true] do
    for incremental in [false, true] do
      for scaled in [false, true] do
        for online in [false, true] do
          let facts ← (Cohesive.Infra.pageRequirements pages incremental scaled online).mapM fun fact => do
            let .str tag := toJson fact | throwError "expected a page guarantee token"
            return variantName ``Cohesive.Infra.PageSourceGuarantee tag
          arms := arms ++ s!"({pages},{incremental},{scaled},{online}) => &[" ++
            String.intercalate ", " facts ++ "],\n"
  return "pub(crate) fn page_needs(shape:(bool,bool,bool,bool)) -> &'static [PageSourceGuarantee] {\n" ++
    "use PageSourceGuarantee::*; match shape {\n" ++ arms ++ "}\n}\n"

private def infraModule : MetaM String := do
  let needs ← pageRequirementsModule
  let decls ← infraNames.mapM declaration
  let common ← realizationNames.mapM declaration
  return "#[cfg(feature = \"host\")]\npub(crate) mod realization {\n" ++
    "use super::Target;\nuse serde::{Deserialize, Serialize};\n" ++
    "pub(crate) const HTTP: &str = " ++ reprStr Cohesive.Realization.httpProfile ++ ";\n" ++
    "pub(crate) const REPEATABLE: &str = " ++ reprStr (toJson Cohesive.Realization.repeatable).compress ++ ";\n" ++
    String.intercalate "\n" common ++ "}\n" ++
    "#[cfg(feature = \"databases\")]\npub(crate) mod infra {\n" ++
    "pub(crate) use super::Isolation;\nuse super::{Capability,Target,Shape,EnumSchema,Expr,Read,ComputationSpec,ViewPolicy,Selector,realization::{Offer,Feature}};\nuse serde::{Deserialize, Serialize};\n" ++
    needs ++ "pub(crate) const ITEM_RULES: &str = " ++ reprStr (toJson Cohesive.Infra.itemRules).compress ++ ";\n" ++
    "pub(crate) const RETAINED_COMMANDS: &str = " ++ reprStr (toJson Cohesive.Infra.retainedCommands).compress ++ ";\n" ++
    "pub(crate) const RETAINED_VARIANT: &str = " ++ reprStr (toJson Cohesive.Infra.retainedVariant).compress ++ ";\n" ++
    "pub(crate) const SCAN_COMMANDS: &str = " ++ reprStr (toJson (Cohesive.Infra.withScan Cohesive.Infra.retainedCommands)).compress ++ ";\n" ++
    "pub(crate) const SCAN_VARIANT: &str = " ++ reprStr (toJson (Cohesive.Infra.withScan Cohesive.Infra.retainedVariant)).compress ++ ";\n" ++
    "pub(crate) const WINDOW_COMMANDS: &str = " ++ reprStr (toJson (Cohesive.Infra.withWindows Cohesive.Infra.retainedCommands)).compress ++ ";\n" ++
    "pub(crate) const WINDOW_VARIANT: &str = " ++ reprStr (toJson (Cohesive.Infra.withWindows Cohesive.Infra.retainedVariant)).compress ++ ";\n" ++
    "pub(crate) const FLOW_BATCH_LIMIT: u64 = " ++ toString Cohesive.Infra.flowBatchLimit ++ ";\n" ++
    "pub(crate) const FLOW_DELAY_LIMIT: u64 = " ++ toString Cohesive.Infra.flowDelayLimit ++ ";\n" ++
    "pub(crate) const DEPLOYMENT: &str = " ++ reprStr Cohesive.Infra.deploymentProfile ++ ";\n" ++
    "pub(crate) const EVENT_SCOPE_EXTENSION: &str = " ++ reprStr Cohesive.Infra.eventScopeExtension ++ ";\n" ++
    "pub(crate) const KEYED_PROFILE: &str = " ++ reprStr Cohesive.Infra.keyedProfile ++ ";\n" ++
    "pub(crate) const PAGE_PROFILE: &str = " ++ reprStr Cohesive.Infra.pageProfile ++ ";\n" ++
    "pub(crate) const SCALED_DEPLOYMENT: &str = " ++ reprStr Cohesive.Infra.scaledDeploymentProfile ++ ";\n" ++
    "pub(crate) const PARTITION_LIMIT: usize = " ++ toString Cohesive.Infra.partitionLimit ++ ";\n" ++
    "pub(crate) const KEYED_PUBLICATION_LIMIT: usize = " ++ toString Cohesive.Infra.keyedPublicationLimit ++ ";\n" ++
    "pub(crate) const ADMISSION_LIMIT: u64 = " ++ toString Cohesive.Infra.admissionLimit ++ ";\n" ++
    "pub(crate) const PROFILE: &str = " ++ reprStr Cohesive.Infra.postgresProfile ++ ";\n" ++
    "pub(crate) const RULES: &str = " ++ reprStr (toJson Cohesive.Infra.postgres).compress ++ ";\n" ++
    String.intercalate "\n" decls ++ "}\n"

/-- Generate the complete Rust contract module from reflected Lean types. -/
elab "rustCodecs%" : term => do
  let declarations ← liftMetaM <| names.mapM fun n => do
    let guard := if n == ``Wire.MigrationStatus then "#[cfg(feature = \"mongodb\")]\n" else ""
    return guard ++ (← declaration n)
  let process ← liftMetaM (processNames.mapM declaration)
  let pins ← liftMetaM do
    let .defnInfo d ← getConstInfo ``Wire.Placement.QueryPins | throwError "expected query pin map"
    return "#[cfg(feature = \"host\")]\n/// Approved physical fingerprints by query identity.\n" ++
      "pub type QueryPins = " ++ (← rustType d.value) ++ ";\n"
  let protocol ← liftMetaM (conversationNames.mapM declaration)
  let channelConstant := fun (name : String) (value : Json) =>
    "pub(crate) const " ++ name ++ ": &str = " ++ reprStr value.compress ++ ";\n"
  let conversations := "#[cfg(feature = \"databases\")]\npub(crate) mod conversation {\n" ++
    "use super::{Shape, Target, infra::Requirements, runtime::{AdapterSelection,PublicationBinding}};\n" ++
    "use serde::{Deserialize, Serialize};\n" ++
    "pub(crate) const PROFILE: &str = " ++ reprStr Cohesive.Protocol.Conversation.profile ++ ";\n" ++
    channelConstant "EXCHANGE_FAMILY" (toJson Cohesive.Protocol.Conversation.exchangeFamily) ++
    channelConstant "LOOPBACK_HTTP" (toJson Cohesive.Protocol.Conversation.httpExchange.profile) ++
    "pub(crate) const MAX_EXCHANGE_MS: u64 = " ++ toString Cohesive.Protocol.Conversation.maxExchangeMs ++ ";\n" ++
    "pub(crate) const REQUEST_LIMIT: usize = " ++ toString Cohesive.Protocol.Conversation.exchangeLimits.requestBytes ++ ";\n" ++
    "pub(crate) const REPLY_LIMIT: usize = " ++ toString Cohesive.Protocol.Conversation.exchangeLimits.replyBytes ++ ";\n" ++
    String.intercalate "\n" protocol ++ "}\n"
  let journal ← liftMetaM journalModule
  let runtime ← liftMetaM runtimeModule
  let infra ← liftMetaM infraModule
  let placement ← liftMetaM (placementNames.mapM declaration)
  let planner := "pub(in crate::plan) mod placement {\n" ++
    "use super::{Direction, Target};\nuse serde::{Deserialize, Serialize};\n" ++
    "pub(in crate::plan) const VERSION: &str = " ++ reprStr Wire.Placement.version ++ ";\n\n" ++
    String.intercalate "\n" placement ++ "}\n"
  let repeatFields ← liftMetaM (variantPayload ``Process.Effect ``Process.Effect.repeatAcrossActivation "pub(in crate::plan) ")
  let repeatRecord := "#[derive(Debug, PartialEq, Eq, Deserialize, Serialize)]\n#[serde(deny_unknown_fields)]\npub(crate) struct Repeat" ++ repeatFields ++ "\n"
  let native := "#[cfg(feature = \"host\")]\npub(in crate::plan) mod process {\n" ++
    "use super::{EnumSchema, Expr, Refinements, Shape, Target, Isolation, WorkflowDurability};\nuse serde::{Deserialize, Serialize};\n\n" ++
    "pub(in crate::plan) const MAX_AWAIT_CLAUSES: usize = " ++ toString Process.maxAwaitClauses ++ ";\n" ++
    "#[cfg(feature = \"databases\")]\npub(in crate::plan) const MAX_AWAIT_DELIVERIES: usize = " ++ toString Process.maxAwaitDeliveries ++ ";\n" ++
    "pub(in crate::plan) const MAX_FINALIZER_MS: u64 = " ++ toString Process.maxFinalizerMs ++ ";\n" ++
    "pub(in crate::plan) const REPLY_DEPTH: usize = " ++ toString Process.replyDepth ++ ";\n" ++
    "pub(in crate::plan) const REPLY_ROWS: usize = " ++ toString Process.replyRows ++ ";\n" ++
    "#[cfg(feature = \"databases\")]\npub(in crate::plan) const REPLY_BYTES: usize = " ++ toString Process.replyBytes ++ ";\n" ++
    "pub(in crate::plan) const REQUEST_PROFILE: &str = " ++ reprStr Wire.requestProfile ++ ";\n" ++
    "pub(in crate::plan) const REQUEST_STAGES: [&str; 3] = [" ++
    String.intercalate ", " ([Wire.startMethod, Wire.successMethod, Wire.failureMethod].map reprStr) ++
    "];\n\n" ++ String.intercalate "\n" (repeatRecord :: process) ++ "}\n"
  return toExpr ("// Generated by lean/Codegen/Codecs.lean. Do not edit.\n" ++
    "use serde::{Deserialize, Serialize};\n\n" ++ frameConstants ++ "\n" ++
    String.intercalate "\n" declarations ++ "\n" ++ native ++ "\n" ++ pins ++ "\n" ++ journal ++ "\n" ++ planner ++ "\n" ++ runtime ++ "\n" ++ infra ++ "\n" ++ conversations)

/-- Write Rust codecs by default or browser diagnostics with `--typescript`. -/
def main (args : List String) : IO Unit :=
  match args with
  | [] => IO.print rustCodecs%
  | ["--typescript"] => IO.print browserContracts%
  | _ => throw (IO.userError "expected no arguments or --typescript")
