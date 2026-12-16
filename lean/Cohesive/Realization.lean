import Cohesive.Portable.Interaction
import Cohesive.Portable.PlacementWire

/-!
# Qualify one logical owner against a connection-scoped offer

Providers advertise a finite supported profile. The two interpreters must
independently check the actual resource and exact subject before any I/O.
A match is conditional on the stated premises, never proof of live readiness.
-/
namespace Cohesive.Realization
open Portable

/-- Protocol properties in the two local profiles. -/
inductive Feature where
  /-- State and operation receipt share a conditional commit. -/
  | conditionalReceipt
  /-- Acknowledged state and deduplication receipts survive host restart. -/
  | retainedReceipts
  /-- One complete, partition-scoped read within the deployment budget. -/
  | boundedRead
  /-- Repeating an identical calculation has no business side effects. -/
  | sideEffectFree
  /-- The provider can reproduce an answer on the selected dataset. -/
  | pinnedDataset
  deriving BEq, Lean.ToJson

/-- Scoped declaration. Endpoint addresses and credentials belong to the host. -/
structure Offer where
  /-- Exact provider operation or storage protocol. -/
  provider : IR.Ref
  /-- Logical account or resource name. -/
  connection : String
  /-- Properties claimed for this particular operation and account. -/
  provides : List Feature
  deriving Lean.ToJson

/-- One exact owner for a versioned application subject. -/
structure Binding where
  /-- Stable entity root or request contract. -/
  subject : IR.Ref
  /-- Resource-specific candidate. -/
  offer : Offer
  deriving Lean.ToJson

/-- Stable reasons for rejecting a construction before connection setup. -/
inductive Rejection where
  /-- No matching logical owner. -/
  | missing
  /-- Several owners for the same subject. -/
  | ambiguous
  /-- Stale subject, invalid provider or empty account. -/
  | incompatible
  /-- Required capability missing from this account. -/
  | unsupported
  deriving BEq, Lean.ToJson

/-- An extra binding cannot silently shadow another connection. -/
def qualify (target : IR.Ref) (needs : List Feature) (candidates : List Binding) :
    Except Rejection Binding := do
  let owners := candidates.filter (·.subject.id == target.id)
  if owners.isEmpty then throw .missing
  let [owner] := owners | throw .ambiguous
  let p := owner.offer.provider
  if owner.subject != target || p.id.trimAscii.isEmpty || p.revision == 0 ||
      p.revision >= 2^53 || owner.offer.connection.trimAscii.isEmpty then throw .incompatible
  if !needs.all (owner.offer.provides.contains ·) then throw .unsupported
  return owner

/-- A repeatable distance query requires both premises. -/
def repeatable : List Feature := [.sideEffectFree, .pinnedDataset]

/-- The remote update and query source must be the same placement. -/
def remoteStore : List Feature := [.conditionalReceipt, .retainedReceipts, .boundedRead]

/-- One fixed-partition secondary resource. The other roots remain in PostgreSQL. -/
structure Cosmos where
  /-- Entity and provider selected together. -/
  binding : Binding
  /-- Physical database. -/
  database : String
  /-- Dedicated observation and receipt container. -/
  container : String
  /-- Exact query consumers accepting separate observations. -/
  independent : List IR.Ref
  /-- Maximum number of remote rows acquired per query. -/
  rows : Nat
  /-- Maximum encoded remote response size. -/
  bytes : Nat
  deriving Lean.ToJson

/-- Reference the query at its authored revision when permitting mixed reads. -/
def independent (q : CatalogQuery db params result) : IR.Ref := ⟨q.id, q.revision⟩

/-- Place one declared entity and its receipts in a dedicated container. -/
def place (entity : Entity s) (offer : Offer) (database container : String)
    (queries : List IR.Ref) (rows bytes : Nat) : Cosmos :=
  ⟨⟨⟨entity.id, entity.revision⟩, offer⟩, database, container, queries, rows, bytes⟩

/-- A separately authored provider schema and repeatability claim. The provider
uses the request's JSON layout directly in this first protocol. -/
structure HttpOperation where
  /-- Independently advertised application contract. -/
  contract : RequestContract
  /-- Connection-scoped capability claim. -/
  offer : Offer
  /-- Dataset revision sent on the wire and checked on the response. -/
  dataset : String
  /-- Absolute path within the configured local origin. -/
  path : String
  /-- End-to-end bound in milliseconds. -/
  timeoutMs : Nat
  /-- Complete response body limit. -/
  bytes : Nat

/-- Keep the nested interaction bytes intact for the existing verifier. -/
structure HttpSpec (C M : Type) where
  /-- Protocol revision. -/
  profile : String
  /-- Selected logical provider. -/
  binding : Binding
  /-- Exact provider-side shape and revision. -/
  contract : C
  /-- Dataset pin for reproducible calculation. -/
  dataset : String
  /-- POST path. -/
  path : String
  /-- Per-dispatch deadline. -/
  timeoutMs : Nat
  /-- Maximum encoded reply. -/
  bytes : Nat
  /-- Verified interaction, including both continuation programs. -/
  program : M
  deriving Lean.ToJson

/-- Local HTTP JSON protocol, one logical receiver and two terminal statuses. -/
def httpProfile := "repeatable-http/1"

/-- Resolve an exact offer before producing the HTTP interpretation of an interaction. -/
def HttpOperation.exportVerified {root : Entity s} {cmd : Schema} {result : EnumSchema}
    {publishes : Events} {request : RequestContract} (op : HttpOperation)
    (plan : Interaction root cmd result publishes request) (partition : String)
    (invariant : Expr s.shape .nil flag) (seed : Record s.shape)
    (valid : Get.validPartition partition = true := by decide) : IO Unit := do
  let binding : Binding := ⟨⟨op.contract.id, op.contract.revision⟩, op.offer⟩
  if let .error why := qualify ⟨request.id, request.revision⟩ repeatable [binding] then
    throw (IO.userError (Lean.toJson why).compress)
  let contract ← IO.ofExcept (Interaction.schema op.contract)
  let demand ← IO.ofExcept (Interaction.schema request)
  unless Lean.toJson contract == Lean.toJson demand do throw (IO.userError "provider schema mismatch")
  if op.timeoutMs == 0 || op.timeoutMs > 30000 || op.bytes == 0 || op.bytes > 1048576 ||
      !Get.validPartition op.dataset || !op.path.startsWith "/" ||
      !((op.path.drop 1).toString.splitOn "/").all Get.validPartition then
    throw (IO.userError "invalid HTTP endpoint or limits")
  let program ← plan.verified partition invariant seed valid
  IO.println (Lean.toJson (HttpSpec.mk httpProfile binding contract op.dataset op.path
    op.timeoutMs op.bytes program)).compress

end Cohesive.Realization
