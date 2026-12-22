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
  pageRequirements infra.pagePublication?.isSome infra.incrementalPages?.isSome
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
end Cohesive.Infra
