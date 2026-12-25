import Cohesive.Portable.IR

/-!
# Secondary index advice

The storage compiler explains paths it can actually issue. These reports
and optional operator measurements are separate from deployment inputs.
They never authorize schema changes or count as capability evidence.
-/
namespace Cohesive.Storage
open Portable.IR

/-- One measured replay. The two time buckets must be disjoint, with
the same operations, multiplicities and data on each side of the pair. -/
structure IndexSample where
  /-- Total time for operations benefiting from lookups, including mixed transactions. -/
  lookupMicros : Nat
  /-- Total time for the remaining write workload. -/
  writeMicros : Nat
  /-- Comparable storage footprint after replay, in bytes. -/
  storageBytes : Nat
  deriving Lean.FromJson, Lean.ToJson

/-- Operator-supplied measurement for adding exactly one missing access path. -/
structure IndexObservation where
  /-- Fingerprint of the baseline deployment. -/
  deployment : String
  /-- Logical connection name. -/
  resource : String
  /-- Exact entity contract. -/
  subject : Ref
  /-- Direct text field on the entity. -/
  field : String
  /-- Reference to the workload, sample size and measurement method. -/
  evidence : String
  /-- Baseline measurements. -/
  baseline : IndexSample
  /-- Replay with only the proposed index added. -/
  indexed : IndexSample
  deriving Lean.FromJson, Lean.ToJson

/-- Signed differences over a single paired workload, with no extrapolation. -/
structure IndexEstimate where
  /-- Operator's evidence reference, retained for review. -/
  evidence : String
  /-- Reduction in lookup workload time, in microseconds. -/
  lookupSavedMicros : Int
  /-- Extra write time, in microseconds. -/
  writeAddedMicros : Int
  /-- Lookup savings less extra write time. Negative means slower. -/
  netSavedMicros : Int
  /-- Increase in storage footprint in bytes. -/
  addedBytes : Int
  deriving Lean.FromJson, Lean.ToJson

/-- Provenance of one selective predicate in the linked application. -/
structure IndexUse where
  /-- Exact catalog operation. -/
  query : Ref
  /-- Source location supplied by the query declaration. -/
  source : String
  deriving Lean.FromJson, Lean.ToJson

/-- A missing declaration and the independently compiled queries that use it. -/
structure IndexRecommendation where
  /-- Exact owner of the proposed index. -/
  subject : Ref
  /-- Direct field for the storage binding's indexes argument. -/
  field : String
  /-- Sorted, distinct catalog query references with a selective text equality. -/
  textEqualityQueries : List IndexUse
  /-- Absent until the caller supplies a matching paired workload. -/
  estimate? : Option IndexEstimate := none
  deriving Lean.FromJson, Lean.ToJson

/-- Offline explanation for one admitted storage authority. -/
structure IndexAdvice where
  /-- Exact deployment fingerprint including effective declarations. -/
  deployment : String
  /-- Logical connection name, never a provider URL. -/
  resource : String
  /-- One entry per undeclared entity and field pair in canonical order. -/
  recommendations : List IndexRecommendation
  deriving Lean.FromJson, Lean.ToJson

end Cohesive.Storage
