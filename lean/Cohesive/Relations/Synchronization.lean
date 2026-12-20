import Cohesive.Relations.Migration

/-!
# Incremental maintenance of rooted relations

This interpretation derives a typed flow graph from the same rooted projections
as placement. The graph exposes the handoffs that a runtime may fuse. One
committed page can invalidate multiple roots and multiple destination extents.
-/
namespace Cohesive
open Portable InteractionGraph

namespace Portable.Wire.Runtime

/-- Bounded local conformance profile. Each request and each page has this limit. -/
def syncLimit := 100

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

/-- How the retained source learns that a subscription has committed. -/
inductive SourceSettlement where
  /-- Progress belongs solely to the reader. -/
  | cursor
  /-- An idempotent provider receipt is owed after local commit. -/
  | explicit
  deriving Lean.ToJson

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
  deriving Lean.ToJson

/-- Providers qualified for retained images and atomic publications. -/
inductive SubscriptionStore where
  /-- A logical PostgreSQL connection name, resolved only by the host. -/
  | postgres : String → SubscriptionStore
  deriving Lean.ToJson

/-- A placement can change independently of the logical subscription. -/
structure SubscriptionPlacement where
  /-- Retained baseline, change log and optional receipt ledger. -/
  source : SubscriptionStore
  /-- One authority for all keyed outputs and their checkpoints. -/
  publication : SubscriptionStore
  deriving Lean.ToJson

/-- A single deployment artifact. There is no second graph to pair at runtime. -/
structure SubscriptionDeployment where
  /-- Logical requirements and checked maintenance. -/
  subscription : Subscription
  /-- Adapter selection and resource references. -/
  placement : SubscriptionPlacement
  deriving Lean.ToJson

/-- One local commit. All source images, keyed outputs and per-input
positions belong to the same boundary. A pending receipt survives restart. -/
structure SubscriptionState where
  /-- Working catalog from which reverse memberships can be rebuilt. -/
  snapshot : Object
  /-- Keyed publication and checkpoints. Trace covers only the latest page. -/
  result : SyncResult
  /-- Exact retained catalog incarnation. -/
  epoch : String
  /-- PostgreSQL log ordinal across inputs, distinct from each input position. -/
  through : Nat
  /-- Stable receipt to obtain before any further read. -/
  pending? : Option String := none
  deriving Lean.ToJson

end Portable.Wire.Runtime

/-- A typed recipe for both graph inspection and subscription execution.
Each constructor retains its source catalog until lowering. -/
inductive Synchronization where
  /-- Maintain a keyed view with nullable lookups. -/
  | view {db result : Shape} (relation : Rooted.Relation db result) (id : IR.Ref) (source : String)
  /-- Maintain all destinations of a migration over one catalog. -/
  | migration {db : Shape} (extents : List (Migration.Extent db))

/-- Requirements for a named consumer, before infrastructure selection. -/
structure Subscription.Config where
  /-- Exact consumer contract revision. -/
  revision : Nat := 1
  /-- The view or migration that determines all feed and destination roles. -/
  maintain : Synchronization
  /-- Stable logical stream name shared by independent consumers. -/
  source : String
  /-- A cursor-only provider cannot satisfy explicit acknowledgement. -/
  settlement : Wire.Runtime.SourceSettlement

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

-- Tuple encoding keeps user names containing separators unambiguous.
private def site (owner : IR.Ref) (role : String) (input := "") : IR.Ref :=
  ⟨(Lean.toJson [owner.id, role, input]).compress, owner.revision⟩

private def connect (id : IR.Ref) (source destination : Node) (location : String)
    (policy : Flow.Requirements := { delivery := .atLeastOnce }) : Flow.Declaration :=
  { target := id, origin := source, destination, location, requires := policy }

private def derive (db : Shape) (catalogRef : IR.Ref) (plans : List (Wire.RootedSpec × Shape))
    (consumer : Option Subscription) :
    Except String (Array Computation × Array Flow) := do
  let first :: _ := plans | throw "missing synchronization projection"
  -- Independent consumers share feed identities but own distinct publication
  -- and settlement nodes. An unbound graph shows all possible receipts.
  let scope := (consumer.map (·.target)).getD catalogRef
  let stream := (consumer.map fun s => site catalogRef "stream" s.source).getD catalogRef
  let settlement := (consumer.map (·.settlement)).getD .explicit
  let snapshot := Node.operator (site scope "snapshot")
  let publish := Node.operator (site scope "publish")
  let catalog := some (Contract.object db)
  let keys := some (Contract.collection (.field "key" text .nil))
  let progress := some (Contract.object (.field "input" text (.field "position" text .nil)))
  let mut nodes : Array Computation := #[{
    node := snapshot, outputs := #[{ boundary := .snapshot snapshot, payload := catalog }] }]
  let mut links := #[]
  let mut feeds : Std.HashSet String := {}
  let mut commitInputs : Array Sink := #[]
  let mut receipts : Array Source := #[]
  for (q, output) in plans do
    let impact := Node.operator (site q.target "impact")
    let hydrate := Node.operator (site q.target "hydrate")
    let project := Node.transform q.target
    let sink := Node.materialization q.target
    let mut changes : Array Sink := #[]
    for (input, _) in q.sources do
      let name := input.name
      let row ← collectionAt name db
      let images := some (Contract.object (.field "before" (.optional row)
        (.field "after" (.optional row) .nil)))
      let feed := Node.changes (site stream "feed" name)
      let boundary := Boundary.occurrence feed
      if !feeds.contains name then
        feeds := feeds.insert name
        nodes := nodes.push { node := feed, outputs := #[{ boundary, payload := images }] }
        if let .explicit := settlement then
          let subscriber := Node.subscription (site scope "settle" name)
          nodes := nodes.push {
            node := subscriber, inputs := #[{ boundary := .message subscriber, payload := progress }] }
          receipts := receipts.push { boundary := .message subscriber, payload := progress }
          links := links.push (connect (site scope "receipt" name) publish subscriber first.1.source
            { delivery := .atLeastOnce, recovery := .untilSettled })
      changes := changes.push { boundary, payload := images }
      links := links.push (connect (site q.target "change" name) feed impact q.source
        { delivery := .atLeastOnce, ordering := .named name, recovery := .untilSettled })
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
  nodes := nodes.push {
    node := publish, inputs := commitInputs,
    outputs := receipts }
  let flows ← (Flow.link scope nodes links.toList).mapError (Lean.toJson · |>.compress)
  return (nodes, flows)

/-- Lower the projections once and link the typed flows before admitting
a deployment. The wire representation stores only their executable roots. -/
private def compile (consumer : Option Subscription) : Synchronization →
    Except String (Wire.Runtime.MaintenanceGraph × Array Computation × Array Flow)
  | @view db result q id source => do
    let spec ← (← q.mapping id.id id.revision source).lower
    unless spec.lookups.isEmpty do throw "maintenance requires an unfiltered view"
    return (.view spec, ← derive db id [(spec, result)] consumer)
  | @migration db extents => do
    let specs ← Migration.lowerAll extents
    let first :: _ := specs | throw "missing migration destination"
    let plans := (specs.zip extents).map fun (s, e) => (s.projection, e.target)
    return (.migration specs, ← derive db first.sourceSchema plans consumer)

/-- Inspect a transformation before selecting a consumer. -/
def graph (m : Synchronization) : Except String (Array Computation × Array Flow) :=
  Prod.snd <$> compile none m

end Synchronization

private def Subscription.compile (s : Subscription) :
    Except String (Wire.Runtime.Subscription × Array Computation × Array Flow) := do
  checkName "name" s.name
  checkName "source" s.source
  unless Flow.validRef s.target do throw "invalid subscription revision"
  let (roots, graph) ← Synchronization.compile (some s) s.maintain
  return (⟨s.target, s.source, s.settlement, roots⟩, graph)

/-- Check logical requirements independently of any infrastructure. -/
def Subscription.lower (s : Subscription) : Except String Wire.Runtime.Subscription :=
  Prod.fst <$> s.compile

/-- Inspect the linked consumer graph. Cursor-only subscriptions have no
provider settlement flow. All destinations still share one publication. -/
def Subscription.graph (s : Subscription) : Except String (Array Computation × Array Flow) :=
  Prod.snd <$> s.compile

/-- Select resources without changing the maintenance graph. The retained
PostgreSQL provider supports both cursor-only and explicit settlement. -/
def Subscription.realize (s : Subscription) (placement : Wire.Runtime.SubscriptionPlacement) :
    Except String Wire.Runtime.SubscriptionDeployment := do
  let spec ← s.lower
  let .postgres source := placement.source
  let .postgres publication := placement.publication
  checkName "source resource" source
  checkName "publication resource" publication
  return ⟨spec, placement⟩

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
