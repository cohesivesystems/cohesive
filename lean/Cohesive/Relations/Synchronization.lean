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
  /-- Exact digest of the interpreted artifact. -/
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

/-- Bind a single retained catalog (one logical feed per input) to a private
publication. Both resource names are resolved only by the host. -/
structure Subscription where
  /-- Stable consumer name in the publication store. -/
  name : String
  /-- Name of the retained baseline and commit log in the source store. -/
  stream : String
  /-- PostgreSQL resource containing the retained input. -/
  source : String
  /-- PostgreSQL resource owning all extents and progress. -/
  publication : String
  /-- Provider obligation pinned at initial provisioning. -/
  settlement : SourceSettlement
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

namespace Synchronization

/-- Declare durable maintenance over a PostgreSQL retained catalog. Each
consumer gets independent checkpoints. A new binding requires a fresh name. -/
def subscribe (name stream source publication : String) (settlement : Wire.Runtime.SourceSettlement) :
    Except String Wire.Runtime.Subscription := do
  for id in [name, stream, source, publication] do
    unless Get.validPartition id && id.utf8ByteSize ≤ 128 do throw s!"invalid subscription name {id}"
  return ⟨name, stream, source, publication, settlement⟩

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

private def derive (db : Shape) (scope : IR.Ref) (plans : List (Wire.RootedSpec × Shape)) :
    Except String (Array Computation × Array Flow) := do
  let first :: _ := plans | throw "missing synchronization projection"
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
      let feed := Node.changes (site scope "feed" name)
      let boundary := Boundary.occurrence feed
      if !feeds.contains name then
        feeds := feeds.insert name
        let subscriber := Node.subscription (site scope "settle" name)
        nodes := nodes.push { node := feed, outputs := #[{ boundary, payload := images }] }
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

/-- Derive a single maintained view. The root key stays available even when
the public result does not select it. Optional lookups may remain unresolved. -/
def view (q : Rooted.Relation db result) (id : IR.Ref) (source : String) := do
  let mapping ← q.mapping id.id id.revision source
  derive db id [(← mapping.lower, result)]

/-- All migration destinations share source feeds and one publication boundary.
Every branch retains its own required joins and contribution identity policy. -/
def migration (extents : List (Migration.Extent db)) :
    Except String (Array Computation × Array Flow) := do
  let specs ← Migration.lowerAll extents
  let first :: _ := specs | throw "missing migration destination"
  derive db first.sourceSchema ((specs.zip extents).map fun (s, e) => (s.projection, e.target))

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
