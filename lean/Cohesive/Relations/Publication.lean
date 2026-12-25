import Cohesive.Portable.Adapter

/-! One publication authority owns a complete subscription. A staged generation
and a row update can both satisfy this contract. An independent swap per output
cannot witness atomic visibility across the maintenance graph. -/
namespace Cohesive
open Portable

namespace Portable.Wire.Runtime

/-- Positive evidence about one configured publication store. -/
inductive PublicationGuarantee where
  /-- All outputs advance at the same visible boundary. -/
  | allExtents
  /-- State, input positions and output changes commit together durably. -/
  | atomicCheckpoint
  /-- One writer owns the turn through commit, including initial installation. -/
  | exclusiveWriter
  /-- The pending receipt survives until confirmation, even after restart. -/
  | pendingReceipt
  /-- A reader observes one complete committed generation. -/
  | snapshotRead
  deriving BEq, Ord, Lean.ToJson

/-- Guarantees cannot be combined across authorities. -/
structure PublicationCapabilities where
  /-- Resource namespace used to reject incompatible connection aliases. -/
  resourceKind : String
  /-- Strictly increasing in declaration order. -/
  guarantees : List PublicationGuarantee
  deriving BEq, Lean.ToJson

/-- Requirements of this interpreter, including conditional graph obligations. -/
def publicationNeeds (multiple feedback : Bool) : List PublicationGuarantee :=
  (if multiple then [.allExtents] else []) ++ [.atomicCheckpoint, .exclusiveWriter] ++
  (if feedback then [.pendingReceipt] else []) ++ [.snapshotRead]

/-- One resource selection with typed, versioned provider evidence. -/
structure PublicationBinding where
  /-- Logical resource name resolved by the host. -/
  resource : String
  /-- Non-secret provider settings and claimed capabilities. -/
  adapter : AdapterSelection PublicationCapabilities
  deriving Lean.ToJson

/-- Preserve the original PostgreSQL encoding for pinned deployments.
New providers all use the same adapter selection. -/
inductive SubscriptionStore where
  /-- Existing PostgreSQL publication row protocol, revision one. -/
  | postgres : String → SubscriptionStore
  /-- Explicit versioned publication provider. -/
  | binding : PublicationBinding → SubscriptionStore
  deriving Lean.ToJson

end Portable.Wire.Runtime

export Portable.Wire.Runtime (PublicationCapabilities PublicationGuarantee PublicationBinding)

/-- Exclusive, atomic publication of a bounded subscription snapshot. -/
def publicationFamily : IR.Ref := ⟨"cohesive/subscription-publication", 1⟩

/-- Select a provider with its own typed configuration. -/
def publicationStore [Lean.ToJson Settings] (resource : String)
    (provider : Adapter Settings PublicationCapabilities) (settings : Settings) :
    Except String Wire.Runtime.SubscriptionStore := do
  return .binding ⟨resource, ← provider.select publicationFamily settings⟩

/-- A store with no options beyond its logical resource name. -/
structure PublicationSettings where
  deriving Lean.ToJson

/-- The original PostgreSQL protocol commits one locked JSONB row. -/
def Postgres.publication : Adapter PublicationSettings PublicationCapabilities :=
  ⟨⟨publicationFamily, ⟨"postgres/checkpoint-publication", 1⟩, ⟨"publication/empty", 1⟩,
    ⟨"postgres", [.allExtents, .atomicCheckpoint, .exclusiveWriter, .pendingReceipt, .snapshotRead]⟩⟩⟩

/-- SQLite switches one pointer to an immutable snapshot inside a write transaction. -/
def SQLite.publication : Adapter PublicationSettings PublicationCapabilities :=
  ⟨⟨publicationFamily, ⟨"sqlite/generation-publication", 1⟩, ⟨"publication/empty", 1⟩,
    ⟨"sqlite", [.allExtents, .atomicCheckpoint, .exclusiveWriter, .pendingReceipt, .snapshotRead]⟩⟩⟩

/-- A local SQLite file provided by the host. -/
def Portable.Wire.Runtime.SubscriptionStore.sqlite (resource : String) : Wire.Runtime.SubscriptionStore :=
  .binding ⟨resource, ⟨SQLite.publication.profile, Lean.toJson ({} : PublicationSettings)⟩⟩

/-- Recover the pinned profile behind a shorthand and validate a single
complete witness before using its evidence in channel assessment. -/
def Portable.Wire.Runtime.SubscriptionStore.resolve (store : Wire.Runtime.SubscriptionStore)
    (multiple feedback : Bool) : Except String PublicationBinding := do
  let b ← match store with
    | .postgres name => pure (⟨name, ← Postgres.publication.select publicationFamily {}⟩ : PublicationBinding)
    | .binding b => pure b
  let p := b.adapter.profile
  let c := p.capabilities
  unless p.family == publicationFamily && [p.provider, p.schema].all Flow.validRef &&
      !c.resourceKind.trimAscii.isEmpty && c.guarantees.Pairwise (fun a b => compare a b == .lt) &&
      (b.adapter.settings matches .obj _) do
    throw s!"publication.invalidEvidence {b.resource}"
  for fact in Wire.Runtime.publicationNeeds multiple feedback do
    unless c.guarantees.contains fact do
      throw s!"publication.guaranteeUnavailable {b.resource} {(Lean.toJson fact).compress}"
  return b

end Cohesive
