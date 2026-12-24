import Cohesive.Deployment

/-! Source obligations for publication into an external serving store.
One authority must supply the whole required set, including derived
indexes and any capture service. The sink has separate obligations. -/
namespace Cohesive.Infra

/-- Guarantees concern observable behavior across restart, not SQL features. -/
inductive PageSourceGuarantee where
  /-- Assemble one complete page at a consistent source version. -/
  | consistentPage
  /-- Capture committed changes durably, including deletion and rollback semantics. -/
  | committedCapture
  /-- A stale worker cannot clear newer work, including after an external ACK. -/
  | fencedProgress
  /-- Remember previously published keys even after their last member moves. -/
  | persistentKeys
  /-- Derive both affected keys for moves, even for concurrent changes to a parent. -/
  | previousAndCurrentKeys
  /-- Resolve dependencies by key or equivalent bounded access. -/
  | boundedLookup
  /-- Checked signed 64-bit arithmetic with exact integral representation. -/
  | exactScale
  /-- Detect an explicit legacy assignment even when the display value repeats. -/
  | writerIntent
  /-- Serialize both writers and the conditional backfill on a logical record. -/
  | atomicCorrection
  /-- Restart safely from durable partial conversion in bounded transactions. -/
  | resumableBatches
  deriving BEq, Lean.ToJson

/-- Independent capability groups shared with the generated host. -/
def pageRequirements (pages incremental scaled online : Bool) : List PageSourceGuarantee :=
  (if pages then [.consistentPage, .committedCapture, .fencedProgress, .persistentKeys] else []) ++
  (if incremental then [.previousAndCurrentKeys, .boundedLookup] else []) ++
  (if scaled || online then [.exactScale] else []) ++
  (if online then [.writerIntent, .atomicCorrection, .resumableBatches] else [])

/-- A scaled reader alone cannot establish that legacy writers are still active. -/
def Deployment.pageSourceNeeds (d : Deployment) (onlineConversion := false) :
    List PageSourceGuarantee :=
  let infra := d.infrastructure
  pageRequirements (infra.pagePublication?.isSome || infra.keyedPublications?.isSome) infra.incrementalPages?.isSome
    ((infra.readTables?.getD []).any (·.scaled?.isSome)) onlineConversion

/-- Diagnostic only. A declaration cannot attest to its own live database. -/
def Deployment.missingPageSourceGuarantees (d : Deployment)
    (observed : List PageSourceGuarantee) (onlineConversion := false) : List PageSourceGuarantee :=
  (d.pageSourceNeeds onlineConversion).filter (!observed.contains ·)

/-- Admit a page source against one trusted host profile. -/
def Deployment.bindPageSource (d : Deployment) (observed : List PageSourceGuarantee)
    (onlineConversion := false) : Except (List PageSourceGuarantee) Unit :=
  match d.missingPageSourceGuarantees observed onlineConversion with
  | [] => .ok ()
  | missing => .error missing

/-- A complete keyed result over a trusted snapshot, without an application or router. -/
def keyedProfile := "cohesive/keyed-materialization@1"

/-- Portable snapshot adapter contract. The plan references exactly this query document. -/
structure KeyedSpec (M : Type) where
  /-- Version of the independent computation profile. -/
  profile : String
  /-- Logical contract independent of placement. -/
  computation : Portable.IR.KeyedPlan
  /-- Positive number of precise units per legacy unit. -/
  unitFactor : Nat
  /-- Whether the adapter must support coexistence of both writer generations. -/
  online : Bool
  /-- Complete query document including shaped sources. -/
  query : M
  deriving Lean.ToJson

private def checkFactor (unitFactor : Nat) (online : Bool) : IO Unit := do
  if unitFactor == 0 || unitFactor > 9223372036854775807 || (online && unitFactor == 1) then
    throw (IO.userError "invalid page binding")

/-- Emit one computation for a snapshot adapter without a route, repository or application. -/
def exportKeyed (definition : Portable.KeyedMaterialization) (unitFactor := 1)
    (online := false) : IO Unit := do
  checkFactor unitFactor online
  let (plan, doc) ← IO.ofExcept definition.lower
  let query ← IO.ofExcept doc.toWire
  IO.println (Lean.toJson (KeyedSpec.mk keyedProfile plan unitFactor online query)).compress

/-- Wire identity of the original route-based snapshot evaluator. -/
def pageProfile := "cohesive/incremental-page@1"

/-- Physical tables, DSNs and serving bindings are local adapter concerns. -/
structure PageSpec (M : Type) where
  /-- Exact version accepted by the snapshot adapter. -/
  profile : String
  /-- Ordered page endpoint in the verified application. -/
  endpoint : String
  /-- Positive number of precise units per legacy unit. -/
  unitFactor : Nat
  /-- Require safe coexistence of legacy and precise writers. -/
  online : Bool
  /-- Verified application model containing the referenced query. -/
  program : M
  deriving Lean.ToJson

/-- Export a checked application for a bounded ordered page over adapter snapshots. -/
def exportPage (app : Cohesive.Portable.Application) (endpoint : String)
    (unitFactor := 1) (online := false) : IO Unit := do
  checkFactor unitFactor online
  if endpoint.isEmpty then
    throw (IO.userError "invalid page binding")
  let program ← app.verifiedModel
  IO.println (Lean.toJson (PageSpec.mk pageProfile endpoint unitFactor online program)).compress

end Cohesive.Infra
