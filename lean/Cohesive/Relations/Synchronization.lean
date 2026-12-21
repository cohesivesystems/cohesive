import Cohesive.ChannelExecution
import Cohesive.Relations.Feed
import Cohesive.Relations.Migration
import Cohesive.Relations.Changes

/-!
# Incremental maintenance of rooted relations

This interpretation derives a typed flow graph from the same rooted projections
as placement. The graph exposes the handoffs that a runtime may fuse. One
committed page can invalidate multiple roots and multiple destination extents.
-/
namespace Cohesive
open Portable InteractionGraph

namespace Portable.Wire.Runtime

/-- One atomic page from one input in a bounded synchronization replay.
Position is a contiguous one-based ordinal local to that input. -/
structure SyncPage where
  /-- Reusing a position requires identical contents. -/
  position : Nat
  /-- Complete images in commit order on the same input. -/
  changes : List RootedChange
  deriving Lean.ToJson

/-- Local interpretation of a retained baseline and ordered change pages. -/
structure SyncReplay where
  /-- All participating source collections at position zero. -/
  baseline : Object
  /-- Independent input positions, interleaved in observation order. -/
  pages : List SyncPage
  deriving Lean.ToJson

/-- Acknowledged progress on one feed. Affected keys are source roots,
including deleted roots and both owners of a moved child. -/
structure SyncStep where
  /-- Logical input name. -/
  input : String
  /-- Last applied page for this input. -/
  position : Nat
  /-- Distinct dirty roots for each participating destination. -/
  affected : Placement.ById (List String)
  deriving Lean.ToJson

/-- One observation of successful local replay. This is never a publication grant. -/
structure SyncResult where
  /-- Digest of the offline artifact or the subscribed maintenance graph. -/
  revision : String
  /-- Destination ID, then document key, then the projected row. -/
  extents : Placement.ById (Placement.ById Payload)
  /-- Latest accepted position per changed input. Absent inputs are at zero. -/
  checkpoints : Placement.ById Nat
  /-- One entry per committed page, excluding retries. -/
  trace : List SyncStep
  deriving Lean.ToJson

/-- How each source learns that a subscription has committed. -/
inductive SourceSettlement where
  /-- Progress belongs solely to the reader. -/
  | cursor
  /-- An idempotent provider receipt is owed after local commit. -/
  | explicit
  /-- Only these named inputs require a provider acknowledgement. -/
  | selected : List String → SourceSettlement
  deriving Lean.ToJson

/-- Receipt routing is a property of the logical input. -/
def SourceSettlement.required (policy : SourceSettlement) (input : String) : Bool :=
  match policy with
  | .cursor => false
  | .explicit => true
  | .selected names => names.contains input

/-- Executable inputs to the maintenance graph. The same checked projections
supply its typed ports, feed roles and the fused interpreter. -/
inductive MaintenanceGraph where
  /-- Root-keyed read semantics with nullable lookups. -/
  | view : RootedSpec → MaintenanceGraph
  /-- All keyed destination extents share one publication. -/
  | migration : List SchemaMapping → MaintenanceGraph
  deriving Lean.ToJson

/-- A logical consumer and its complete maintenance contract. -/
structure Subscription where
  /-- Stable consumer identity and revision. -/
  target : IR.Ref
  /-- Logical catalog of retained changes, independent of provider. -/
  source : String
  /-- When successful delivery requires a separate provider receipt. -/
  settlement : SourceSettlement
  /-- Checked graph roots, including every input and output revision. -/
  maintain : MaintenanceGraph
  /-- Additional demand, omitted for the default retained-log contract. -/
  requirements? : Option FeedRequirements := none
  /-- A view with an independent capture contract pins its source catalog.
  Inferred views and migrations retain their original graph-scoped history. -/
  sourceSchema? : Option IR.Ref := none
  deriving Lean.ToJson

/-- Evidence for the complete-image pull protocol. The versioned family
requires fenced bootstrap, ordered replay and complete before/after images. -/
structure FeedCapabilities where
  /-- Domains may be shared only by compatible resource kinds. -/
  resourceKind : String
  /-- Whether successful publication owes explicit provider feedback. -/
  requiresReceipt : Bool
  /-- Guarantees supplied by this exact reader revision. -/
  delivery : FeedDelivery
  deriving BEq, Lean.ToJson

/-- A checked provider and its physical input mapping. -/
structure FeedPlacement where
  /-- Maps exactly one logical input to its physical source. -/
  mapping : Placement.RootedTable
  /-- Data-only selection with provider-specific settings. -/
  adapter : AdapterSelection FeedCapabilities
  deriving Lean.ToJson

/-- Bind a stable position owner to one change source within a deployment. -/
structure ChangeFeedBinding (Provider : Type) where
  /-- Cursor identity, independent of the resource and input names. -/
  id : String
  /-- Authoring declaration or lowered placement. -/
  provider : Provider
  deriving Lean.ToJson

/-- The retained catalog orders all inputs together. Independent feeds
supply separate positions and are polled in canonical feed ID order. -/
inductive SubscriptionSource (Provider : Type) where
  /-- Existing retained complete-image catalog. -/
  | postgres : String → SubscriptionSource Provider
  /-- Bootstrap under a writer fence, then follow independent native positions. -/
  | feeds : List (ChangeFeedBinding Provider) → SubscriptionSource Provider
  deriving Lean.ToJson

/-- Portable checkpoint envelope. Only the owning provider interprets the token. -/
structure ChangeFeedCursor where
  /-- Physical source incarnation and admitted schema. -/
  scope : String
  /-- Opaque position interpreted only by the selected provider. -/
  token : String
  deriving Lean.ToJson

/-- A placement can change independently of the logical subscription. -/
structure SubscriptionPlacement (Provider : Type) where
  /-- Binding for every required input. -/
  source : SubscriptionSource Provider
  /-- One authority for all keyed outputs and their checkpoints. -/
  publication : SubscriptionStore
  deriving Lean.ToJson

/-- A single deployment artifact. There is no second graph to pair at runtime. -/
structure SubscriptionDeployment where
  /-- Logical requirements and checked maintenance. -/
  subscription : Subscription
  /-- Adapter selection and resource references. -/
  placement : SubscriptionPlacement FeedPlacement
  deriving Lean.ToJson

/-- One local commit. All source images, keyed outputs and per-input
positions belong to the same boundary. A pending receipt survives restart. -/
structure SubscriptionState where
  /-- Working catalog from which reverse memberships can be rebuilt. -/
  snapshot : Object
  /-- Keyed publication and checkpoints. Trace covers only the latest page. -/
  result : SyncResult
  /-- Exact source incarnation at provisioning. -/
  epoch : String
  /-- Published page count across inputs, distinct from each input position. -/
  through : Nat
  /-- Provider positions keyed by feed ID, committed with the corresponding source images. -/
  cursors? : Option (Placement.ById ChangeFeedCursor) := none
  /-- Stable receipt to obtain before any further read. -/
  pending? : Option String := none
  deriving Lean.ToJson

end Portable.Wire.Runtime

export Portable.Wire.Runtime (FeedCapabilities FeedDelivery FeedGuarantee FeedRequirements)

/-- Pull protocol for bounded complete images with scoped resumable progress. -/
def changeFeedFamily : IR.Ref := ⟨"cohesive/change-feed", 2⟩

/-- A provider declaration checks a mapping against the actual graph input.
The validator runs only during lowering and reports exclusive resource claims. -/
structure ChangeFeedProvider where
  /-- The physical source and its logical role. -/
  mapping : Wire.Placement.RootedTable
  /-- Return the verified selection and resource-local exclusive names. -/
  prepare : Wire.MappingSource → Except String (AdapterSelection FeedCapabilities × List (String × String))

/-- Attach a typed adapter to the family. A provider owns its mapping rules
and any additional names that must be exclusive within a resource. -/
def ChangeFeedProvider.define [Lean.ToJson Settings] (mapping : Wire.Placement.RootedTable)
    (adapter : Adapter Settings FeedCapabilities) (settings : Settings)
    (check : Wire.MappingSource → Except String (List (String × String))) : ChangeFeedProvider :=
  ⟨mapping, fun input => do return (← adapter.select changeFeedFamily settings, ← check input)⟩

/-- A feed declaration retains its provider until realization. -/
abbrev ChangeFeedBinding := Wire.Runtime.ChangeFeedBinding ChangeFeedProvider

/-- Bind a mapped change source. The logical input name is the default
feed identity. Supply a distinct ID to name its checkpoint explicitly. -/
def changeFeed (provider : ChangeFeedProvider)
    (id : String := provider.mapping.input) : ChangeFeedBinding :=
  ⟨id, provider⟩

/-- A typed recipe for both graph inspection and subscription execution.
Each constructor retains its source catalog until lowering. -/
inductive Synchronization where
  /-- Maintain a keyed view with nullable lookups. -/
  | view {db result : Shape} (relation : Rooted.Relation db result) (id : IR.Ref) (source : String)
  /-- Maintain all destinations of a migration over one catalog. -/
  | migration {db : Shape} (extents : List (Migration.Extent db))

/-- Select an independent catalog or infer the source contracts from
the maintained projections for a consumer-local declaration. -/
inductive Subscription.Inputs where
  /-- Derive roles and revision from the existing graph. -/
  | inferred (name : String)
  /-- Check every used role against an independently authored source. -/
  | declared (catalog : ChangeCatalog)

instance : Coe String Subscription.Inputs := ⟨.inferred⟩
instance : Coe ChangeCatalog Subscription.Inputs := ⟨.declared⟩

/-- History name, independent of how the input contracts were obtained. -/
def Subscription.Inputs.name : Subscription.Inputs → String
  | .inferred n => n
  | .declared c => c.name

private def Subscription.Inputs.catalog? : Subscription.Inputs → Option ChangeCatalog
  | .inferred _ => none
  | .declared c => some c

/-- Requirements for a named consumer, before infrastructure selection. -/
structure Subscription.Config where
  /-- Exact consumer contract revision. -/
  revision : Nat := 1
  /-- The view or migration that determines all feed and destination roles. -/
  maintain : Synchronization
  /-- Logical catalog or a history name for inferred inputs. -/
  source : Subscription.Inputs
  /-- A cursor-only provider cannot satisfy explicit acknowledgement. -/
  settlement : Wire.Runtime.SourceSettlement
  /-- Additional demand on every input to this subscription. -/
  requirements : FeedRequirements := {}

/-- A logical subscription can be realized against multiple resource sets. -/
structure Subscription extends Subscription.Config where
  /-- Durable consumer identity within the publication store. -/
  name : String

/-- Declare a consumer of the exact graph supplied by the author. -/
def subscription (name : String) (config : Subscription.Config) : Subscription := ⟨config, name⟩

private def checkName (role value : String) : Except String Unit := do
  unless Get.validPartition value && value.utf8ByteSize ≤ 128 do
    throw s!"invalid subscription {role}"

/-- Consumer identity used for publication and flow scope. -/
def Subscription.target (s : Subscription) : IR.Ref := ⟨s.name, s.revision⟩

namespace Synchronization

private def collectionAt (name : String) : Shape → Except String Shape
  | .nil => throw s!"missing synchronization input {name}"
  | .field n (.collection row) rest => if name == n then pure row else collectionAt name rest
  | .field _ _ rest => collectionAt name rest

-- Keep the actual scans with the linked ports. Both placement and
-- inspection use these same sources, including shared migration inputs.
private structure Linked where
  scans : Std.TreeMap String StreamRelation
  graph : Array Computation × Array Flow

private def receiptNode (scope : IR.Ref) (name : String) :=
  Node.subscription (site scope "settle" name)

private def connect (id : IR.Ref) (source destination : Node) (location : String)
    (policy : Flow.Requirements := { delivery := .atLeastOnce }) : Flow.Declaration :=
  { target := id, origin := source, destination, location, requires := policy }

private def derive (db : Shape) (catalogRef : IR.Ref) (plans : List (Wire.RootedSpec × Shape))
    (consumer : Option Subscription) :
    Except String Linked := do
  let first :: _ := plans | throw "missing synchronization projection"
  -- Independent consumers share feed identities but own distinct publication
  -- and settlement nodes. An unbound graph shows all possible receipts.
  let scope := (consumer.map (·.target)).getD catalogRef
  let history := consumer.map (·.source.name)
  let declared := consumer.bind (·.source.catalog?)
  if let some c := declared then
    unless c.db == db do throw "change catalog layout differs from maintenance input"
    unless c.schema == catalogRef do throw "change catalog revision differs from migration source"
  let settlement := (consumer.map (·.settlement)).getD .explicit
  let demand := (consumer.map (·.requirements)).getD {}
  let snapshot := Node.operator (site scope "snapshot")
  let publish := Node.operator (site scope "publish")
  let catalog := some (Contract.object db)
  let keys := some (Contract.collection (.field "key" text .nil))
  let progress := some (Contract.object (.field "input" text (.field "position" text .nil)))
  let mut nodes : Array Computation := #[{
    node := snapshot, outputs := #[{ boundary := .snapshot snapshot, payload := catalog }] }]
  let mut links := #[]
  let mut scans : Std.TreeMap String StreamRelation := {}
  let mut commitInputs : Array Sink := #[]
  let mut receipts : Array Source := #[]
  for (q, output) in plans do
    let impact := Node.operator (site q.target "impact")
    let hydrate := Node.operator (site q.target "hydrate")
    let project := Node.transform q.target
    let sink := Node.materialization q.target
    let mut changes : Array Sink := #[]
    for (input, owner) in q.sources do
      let name := input.name
      let prior := scans[name]?
      let scan ← match prior with
        | some prior => pure prior
        | none => do
          let row ← collectionAt name db
          if let some c := declared then
            let some role := c.lookup? name | throw s!"missing change role {name}"
            unless role.row == row do throw s!"{name}: change role has a different row layout"
            unless role.key == input.key do
              throw s!"{name}: source key {role.key} differs from maintenance key {input.key}"
            unless role.owner? == owner do
              throw s!"{name}: source owner {role.owner?.getD "<none>"} differs from maintenance owner {owner.getD "<none>"}"
            pure role.changes
          else
            let role : Storage.ChangeInput := ⟨changeRef catalogRef history name, row, input.key, owner⟩
            pure role.changes
      let feed := Node.stream scan.source
      let boundary := Boundary.occurrence feed
      if prior.isNone then
        scans := scans.insert name scan
        nodes := nodes.push {
          node := feed, outputs := #[{ boundary, payload := some (.object scan.source.fields) }] }
        if settlement.required name then
          let subscriber := receiptNode scope name
          nodes := nodes.push {
            node := subscriber, inputs := #[{ boundary := .message subscriber, payload := progress }] }
          receipts := receipts.push { boundary := .message subscriber, payload := progress }
          links := links.push (connect (site scope "receipt" name) publish subscriber first.1.source
            Wire.Runtime.receiptRequirements)
      changes := changes.push { boundary, payload := some (.object scan.result) }
      links := links.push (connect (site q.target "change" name) feed impact q.source
        (demand.changes name))
    -- Every selected root produces one replacement or a tombstone, even
    -- when the destination groups several roots under one projected key.
    let rows := some (Contract.collection (.field "root" text (.field "value" (.optional output) .nil)))
    nodes := nodes.push {
      node := impact, inputs := changes, outputs := #[{ boundary := .result impact, payload := keys }] }
    nodes := nodes.push {
      node := hydrate
      inputs := #[{ boundary := .result impact, payload := keys },
                  { boundary := .snapshot snapshot, payload := catalog }]
      outputs := #[{ boundary := .result hydrate, payload := catalog }] }
    nodes := nodes.push {
      node := project, inputs := #[{ boundary := .result hydrate, payload := catalog }]
      outputs := #[{ boundary := .result project, payload := rows }] }
    nodes := nodes.push {
      node := sink, inputs := #[{ boundary := .result project, payload := rows }]
      outputs := #[{ boundary := .result sink, payload := rows }] }
    commitInputs := commitInputs.push { boundary := .result sink, payload := rows }
    links := links ++ #[
      connect (site q.target "keys") impact hydrate q.source,
      connect (site q.target "read") snapshot hydrate q.source,
      connect (site q.target "observations") hydrate project q.source,
      connect (site q.target "contributions") project sink q.source,
      connect (site q.target "stage") sink publish q.source]
  if let .selected names := settlement then
    if names.isEmpty || names.eraseDups != names || names.any (!scans.contains ·) then
      throw "expected distinct known settlement inputs"
  nodes := nodes.push {
    node := publish, inputs := commitInputs,
    outputs := receipts }
  let flows ← (Flow.link scope nodes links.toList).mapError (Lean.toJson · |>.compress)
  return ⟨scans, nodes, flows⟩

/-- Lower the projections once and link the typed flows before admitting
a deployment. The wire representation stores only their executable roots. -/
private def compile (consumer : Option Subscription) : Synchronization →
    Except String (Wire.Runtime.MaintenanceGraph × Option IR.Ref × Linked)
  | @view db result q id source => do
    let spec ← (← q.mapping id.id id.revision source).lower
    unless spec.lookups.isEmpty do throw "maintenance requires an unfiltered view"
    let schema := (consumer.bind (·.source.catalog?)).map (·.schema)
    return (.view spec, schema, ← derive db (schema.getD id) [(spec, result)] consumer)
  | @migration db extents => do
    let specs ← Migration.lowerAll extents
    let first :: _ := specs | throw "missing migration destination"
    let plans := (specs.zip extents).map fun (s, e) => (s.projection, e.target)
    return (.migration specs, none, ← derive db first.sourceSchema plans consumer)

/-- Inspect a transformation before selecting a consumer. -/
def graph (m : Synchronization) : Except String (Array Computation × Array Flow) :=
  (·.2.2.graph) <$> compile none m

end Synchronization

private def Subscription.compile (s : Subscription) :
    Except String (Wire.Runtime.Subscription × Synchronization.Linked) := do
  checkName "name" s.name
  checkName "source" s.source.name
  unless Flow.validRef s.target do throw "invalid subscription revision"
  let requirements ← s.requirements.normalize
  let (roots, schema, graph) ← Synchronization.compile (some s) s.maintain
  let settlement := match s.settlement with
    | .selected names => .selected names.mergeSort
    | other => other
  let demand := if requirements == {} then none else some requirements
  return (⟨s.target, s.source.name, settlement, roots, demand, schema⟩, graph)

/-- Check logical requirements independently of any infrastructure. -/
def Subscription.lower (s : Subscription) : Except String Wire.Runtime.Subscription :=
  Prod.fst <$> s.compile

/-- Inspect the linked consumer graph. Cursor-only subscriptions have no
provider settlement flow. All destinations still share one publication. -/
def Subscription.graph (s : Subscription) : Except String (Array Computation × Array Flow) :=
  (·.2.graph) <$> s.compile

/-- One unfiltered scan per logical input, in name order. Consumers sharing
a source see the same occurrences even if their settlement policies differ. -/
def Subscription.streams (s : Subscription) : Except String (List (String × StreamRelation)) := do
  return (← s.compile).2.scans.toList

/-- Portable inspection of the linked sources. Schemas remain in the rooted mappings. -/
def Subscription.streamRefs (s : Subscription) : Except String Lean.Json := do
  return Lean.Json.mkObj ((← s.streams).map fun (name, scan) => (name, Lean.toJson scan.source))

/-- The original source catalog, before projection or physical mapping. -/
def Synchronization.catalog : Synchronization → Shape
  | @view db .. | @migration db .. => db

/-- Resolve a typed source role to the scan used by maintenance. A path to
an unused catalog collection cannot manufacture a new stream. -/
def Subscription.changes (s : Subscription) (path : Path s.maintain.catalog (.collection row)) :
    Except String StreamRelation := do
  let some name := path.directName | throw "expected a direct subscription input"
  let some scan := (← s.compile).2.scans[name]? | throw s!"unused subscription input {name}"
  return scan

private def Portable.Wire.Runtime.Subscription.inputs (spec : Wire.Runtime.Subscription) :
    List Wire.MappingSource :=
  match spec.maintain with
  | .view q => q.sources.map Prod.fst
  | .migration ms => ms.flatMap fun m => m.projection.sources.map Prod.fst

private def bindFeeds (spec : Wire.Runtime.Subscription)
    (feeds : List ChangeFeedBinding) (destination : PublicationBinding) :
    Except String (List (Wire.Runtime.ChangeFeedBinding Wire.Runtime.FeedPlacement)) := do
  let inputs := spec.inputs
  let mut covered := []
  let mut ids : Std.HashMap String String := {}
  let mut profiles := []
  let mut claims := []
  let mut domains := [(destination.resource, destination.adapter.profile.capabilities.resourceKind)]
  let mut bound := []
  let mut resources := []
  for feed in feeds do
    checkName "feed ID" feed.id
    let t := feed.provider.mapping
    if let some prior := ids[feed.id]? then
      throw s!"duplicate change feed ID {feed.id} for inputs {prior} and {t.input}"
    ids := ids.insert feed.id t.input
    checkName "feed resource" t.domain
    let some i := inputs.find? (fun (i : Wire.MappingSource) => i.name == t.input) | throw s!"unknown feed {t.input}"
    if covered.contains i.name || resources.contains (t.domain, t.table) then
      throw s!"duplicate feed for {i.name}"
    if !i.nullable.isEmpty then throw s!"change feed requires non-null inputs for {i.name}"
    let (adapter, exclusive) ← feed.provider.prepare i
    let p := adapter.profile
    unless p.family == changeFeedFamily && !p.capabilities.resourceKind.trimAscii.isEmpty do
      throw s!"invalid change feed profile for {i.name}"
    if profiles.any (fun (other : AdapterProfile FeedCapabilities) =>
        other.provider == p.provider && other != p) then throw s!"conflicting profile for {p.provider.id}"
    profiles := p :: profiles
    let context := s!"feed {feed.id} input {i.name} via {p.provider.id}@{p.provider.revision}"
    unless p.capabilities.requiresReceipt == spec.settlement.required i.name do
      throw s!"{context}: feed.settlementMismatch incompatible settlement for {i.name}"
    if domains.any (fun (d, k) => d == t.domain && k != p.capabilities.resourceKind) then
      throw s!"mixed feed providers for {t.domain}"
    domains := (t.domain, p.capabilities.resourceKind) :: domains
    for (kind, name) in exclusive do
      if claims.contains (t.domain, kind, name) then throw s!"duplicate {kind} {name} for {t.domain}"
      claims := (t.domain, kind, name) :: claims
    bound := (⟨feed.id, ⟨t, adapter⟩⟩ : Wire.Runtime.ChangeFeedBinding Wire.Runtime.FeedPlacement) :: bound
    covered := i.name :: covered
    resources := (t.domain, t.table) :: resources
  for i in inputs do
    unless covered.contains i.name do throw s!"missing change feed {i.name}"
  return bound.mergeSort fun a b => a.id ≤ b.id

/-- One logical ordering domain. A retained catalog can share one physical
cursor across several such domains. The report is derived, never executable input. -/
structure FeedAssessment where
  /-- Logical input in the maintenance graph. -/
  input : String
  /-- Independent feed ID, absent for the shared retained log. -/
  feed? : Option String
  /-- Resource supplying changes. -/
  resource : String
  /-- Atomic publication and checkpoint authority. -/
  publication : String
  /-- Common channel decision for every impact branch and optional receipt. -/
  channel : Channel.Report
  /-- Reader obligations unmet by this exact configuration. -/
  gaps : List Wire.Runtime.FeedGap
  deriving Lean.ToJson

/-- Both transport and capture evidence must hold at the same boundary. -/
def FeedAssessment.accepted (a : FeedAssessment) : Bool :=
  a.channel.selected?.isSome && a.gaps.isEmpty

private def assessInput (spec : Wire.Runtime.Subscription) (linked : Synchronization.Linked)
    (store : PublicationBinding) (resource input : String) (feed : Option String) (provider : IR.Ref)
    (delivery : FeedDelivery) : Except String FeedAssessment := do
  let publication := store.resource
  let some scan := linked.scans[input]? | throw s!"missing change stream for {input}"
  let origin := Node.stream scan.source
  let destination := Synchronization.receiptNode spec.target input
  let directions := linked.graph.2.filter fun f =>
    f.declaration.origin == origin || f.declaration.destination == destination
  let receipt := directions.filter (·.declaration.destination == destination)
  let branches := spec.inputs.countP (·.name == input)
  unless branches > 0 && directions.size == branches + receipt.size &&
      receipt.size == (if spec.settlement.required input then 1 else 0) do
    throw s!"missing change or feedback direction for {input}"
  let gaps := (spec.requirements?.getD {}).gaps delivery
  if let [gap@(.invalid _)] := gaps then
    throw s!"input {input} via {provider.id}@{provider.revision}: {gap}"
  -- Validated names are nonempty. The empty feed slot marks the shared catalog.
  let id := (Lean.toJson [spec.target.id, spec.source, resource, feed.getD "", input, publication]).compress
  let channel : Channel := {
    target := ⟨id, spec.target.revision⟩
    variants := [delivery.channelVariant input provider store.adapter.profile.provider] }
  let report ← (channel.assess directions .coupled).mapError (Lean.toJson · |>.compress)
  return ⟨input, feed, resource, publication, report, gaps⟩

private def Subscription.plan (s : Subscription)
    (placement : Wire.Runtime.SubscriptionPlacement ChangeFeedProvider) :
    Except String (Wire.Runtime.SubscriptionDeployment × List FeedAssessment) := do
  let (spec, linked) ← s.compile
  let multiple := match spec.maintain with
    | .view _ => false
    | .migration ms => ms.length > 1
  let feedback := spec.inputs.any fun i => spec.settlement.required i.name
  let publication ← placement.publication.resolve multiple feedback
  checkName "publication resource" publication.resource
  let assess := assessInput spec linked publication
  match placement.source with
  | .postgres source =>
    checkName "source resource" source
    if source == publication.resource && publication.adapter.profile.capabilities.resourceKind != "postgres" then
      throw s!"mixed feed providers for {source}"
    if let .selected _ := s.settlement then throw "retained catalog requires uniform settlement"
    let inputs := linked.scans.keys
    let decisions ← inputs.mapM fun input =>
      assess source input none ⟨"postgres/retained-catalog", 2⟩ Wire.Runtime.retainedDelivery
    return (⟨spec, ⟨.postgres source, placement.publication⟩⟩, decisions)
  | .feeds feeds =>
    let bound ← bindFeeds spec feeds publication
    let decisions ← bound.mapM fun f => do
      let m := f.provider.mapping
      let p := f.provider.adapter.profile
      assess m.domain m.input (some f.id) p.provider p.capabilities.delivery
    return (⟨spec, ⟨.feeds bound, placement.publication⟩⟩, decisions)

/-- Inspect every input, including rejected configurations, before deployment.
Malformed bindings fail before a report can be produced. -/
def Subscription.channels (s : Subscription)
    (placement : Wire.Runtime.SubscriptionPlacement ChangeFeedProvider) :
    Except String (List FeedAssessment) :=
  Prod.snd <$> s.plan placement

private def Subscription.admit (s : Subscription)
    (placement : Wire.Runtime.SubscriptionPlacement ChangeFeedProvider) :
    Except String (Wire.Runtime.SubscriptionDeployment × List FeedAssessment) := do
  let (deployment, decisions) ← s.plan placement
  for a in decisions do
    unless a.accepted do
      let context := match a.feed?, a.channel.alternatives[0]? with
        | some id, some candidate =>
          let p := candidate.variant.target
          s!"feed {id} input {a.input} via {p.id}@{p.revision}"
        | _, _ => s!"retained catalog {a.resource}"
      if !a.gaps.isEmpty then throw s!"{context}: {String.intercalate ", " (a.gaps.map toString)}"
      throw s!"{context}: incompatible channel {(Lean.toJson a.channel).compress}"
  return (deployment, decisions)

/-- Select a coherent channel for every logical input before emitting the
deployment. Only graph roots and pinned provider evidence cross the wire. -/
def Subscription.realize (s : Subscription) (placement : Wire.Runtime.SubscriptionPlacement ChangeFeedProvider) :
    Except String Wire.Runtime.SubscriptionDeployment :=
  Prod.fst <$> s.admit placement

/-- Explain publication and recovery for each admitted input. A cursor-only
input still shares the checkpoint with every other branch of the graph. -/
def Subscription.executionPlans (s : Subscription)
    (placement : Wire.Runtime.SubscriptionPlacement ChangeFeedProvider) :
    Except String (List Channel.Execution.Plan) := do
  let (deployment, decisions) ← s.admit placement
  let spec := deployment.subscription
  return decisions.map fun a =>
    Channel.Execution.explain spec.target a.publication
      (if spec.settlement.required a.input then .checkpoint else .local) (some a.input)

namespace Synchronization

/-- Lower one nonempty page of committed changes from the same typed input. -/
def page (source : Path db (.collection row)) (position : Nat) (changes : List (Rooted.Change row)) :
    Except String Wire.Runtime.SyncPage := do
  if position == 0 || changes.isEmpty || changes.length > Wire.Runtime.syncLimit then throw "invalid replay page"
  return ⟨position, ← changes.mapM (·.toWire source)⟩

/-- Construct a local trace from a complete baseline. Positions are per input. -/
def replay (baseline : Record db) (pages : List Wire.Runtime.SyncPage) :
    Except String Wire.Runtime.SyncReplay := do
  if pages.length > Wire.Runtime.syncLimit then throw "replay page limit exceeded"
  let fields ← (encode db baseline).getObj?
  return ⟨Std.TreeMap.ofList fields.toList, pages⟩

/-- Replace the complete contribution of each dirty root. Absence is represented
by a missing contribution, including after a deletion. -/
def refresh (old current : String → Option α) (dirty : String → Bool) (root : String) : Option α :=
  if dirty root then current root else old root

/-- Reprojection is equivalent to a clean rebuild when the impact set covers
every changed contribution. The routing strategy owes this premise. -/
theorem refresh_exact (old current : String → Option α) (dirty : String → Bool)
    (covers : ∀ root, dirty root = false → old root = current root) :
    refresh old current dirty = current := by
  funext root
  cases h : dirty root <;> simp [refresh, h, covers]

/-- Dirty sets for a state consumer may be unioned at the same final cut.
This equation says nothing about preserving the individual occurrences. -/
theorem refresh_union (old current : String → Option α) (a b : String → Bool) :
    refresh (refresh old current a) current b = refresh old current (fun k => a k || b k) := by
  funext root
  cases ha : a root <;> cases hb : b root <;> simp [refresh, ha, hb]

end Synchronization
end Cohesive
