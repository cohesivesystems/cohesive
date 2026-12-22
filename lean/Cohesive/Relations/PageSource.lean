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

/-- Infer minimum guarantees for the page publisher and optional online conversion.
A scaled reader alone cannot establish that legacy writers are still active. -/
def Deployment.pageSourceNeeds (d : Deployment) (onlineConversion := false) :
    List PageSourceGuarantee :=
  let infra := d.infrastructure
  let base : List PageSourceGuarantee := if infra.pagePublication?.isSome then
    [.consistentPage, .committedCapture, .fencedProgress, .persistentKeys] else []
  let incremental := if infra.incrementalPages?.isSome then
    [PageSourceGuarantee.previousAndCurrentKeys, .boundedLookup] else []
  let scaled := (infra.readTables?.getD []).any (·.scaled?.isSome)
  base ++ incremental ++ (if scaled || onlineConversion then [.exactScale] else []) ++
    (if onlineConversion then [.writerIntent, .atomicCorrection, .resumableBatches] else [])

/-- Diagnostic only. A declaration cannot attest to its own live database. -/
def Deployment.missingPageSourceGuarantees (d : Deployment)
    (observed : List PageSourceGuarantee) (onlineConversion := false) : List PageSourceGuarantee :=
  (d.pageSourceNeeds onlineConversion).filter (!observed.contains ·)

end Cohesive.Infra
