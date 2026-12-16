import Cohesive.Infra
import Cohesive.Realization
import Cohesive.Portable.ApplicationJson

/-!
# Deploy a verified application

Keep deployment policy out of the application. This first construction runs
optimistic entity updates and serial workflow replay with a PostgreSQL coordinator.
A bounded polling queue has a separate, explicitly accepted failure boundary.
-/
namespace Cohesive.Infra
open Portable

/-- Changes to the executable deployment contract require a new profile. -/
def deploymentProfile := "postgres-serial/1"

/-- Maximum retained polling identities per host, including completed operations. -/
def admissionLimit : Nat := 100000

/-- Commit acknowledgment requested from each PostgreSQL session. -/
inductive Durability where
  /-- Require local WAL flush before acknowledging a commit. -/
  | synchronous
  /-- Acknowledged steps may disappear after a database crash. -/
  | asynchronous
  deriving BEq, Lean.ToJson

/-- Isolation expected on the serving sessions. -/
inductive Isolation where
  /-- A fresh snapshot per statement with explicit conditional writes. -/
  | readCommitted
  /-- Requires handling serialization failures beyond this adapter's protocol. -/
  | serializable
  deriving BEq, Lean.ToJson

/-- Operator-owned database requirements. Credentials remain runtime inputs. -/
structure Postgres where
  /-- Exact server major version. -/
  version : Nat
  /-- Required acknowledgment mode. -/
  durability : Durability := .synchronous
  /-- Expected session default for application transactions. -/
  isolation : Isolation := .readCommitted
  deriving Lean.ToJson

/-- Execution protocol for writers of a single entity. -/
inductive EntityExecution where
  /-- Evaluate concurrently, fence publication on the subject version. -/
  | optimistic
  /-- Require non-overlapping turns, including during handoff. -/
  | exclusiveTurns
  deriving BEq, Lean.ToJson

/-- Who is responsible for resuming an interrupted invocation. -/
inductive ProcessExecution where
  /-- A caller can replay the same occurrence and input in step order. -/
  | serialReplay
  /-- A scheduler must discover unfinished invocations and resume them. -/
  | automaticRecovery
  deriving BEq, Lean.ToJson

/-- Acceptance is scoped to loss of queued work and polling identities on
host restart. It grants no waiver for storage, execution or delivery. -/
structure AcceptAdmissionLoss where
  /-- Accountable operator or team. -/
  owner : String
  /-- Why this deployment can tolerate outstanding requests disappearing. -/
  reason : String
  deriving Lean.ToJson

/-- In-process admission with a lifetime bound on distinct requests. -/
structure LocalAdmission where
  /-- Count completed requests too, so retries keep their identity. -/
  capacity : Nat
  /-- Without explicit acceptance, deployment is blocked. -/
  acceptLoss? : Option AcceptAdmissionLoss := none
  deriving Lean.ToJson

/-- One versioned composition, reusable across compatible applications. -/
structure Infrastructure where
  /-- Stable identity scoped by the operator. -/
  id : String
  /-- Positive exact revision of this composition. -/
  revision : Nat
  /-- Coordinator and default authority for entities and their step receipts. -/
  storage : Postgres
  /-- Optional secondary authority with co-located receipts and explicit mixed reads. -/
  cosmos? : Option Realization.Cosmos := none
  /-- How entity writes are serialized. -/
  entities : EntityExecution
  /-- How workflow progress is recovered. -/
  processes : ProcessExecution
  /-- Queue retention and risk owner. -/
  admission : LocalAdmission
  deriving Lean.ToJson

/-- Stable deployment diagnostics, distinct from the underlying receipt checks. -/
inductive Gap where
  /-- Supply a nonblank name and an exact positive revision. -/
  | invalidIdentity
  /-- Choose a valid PostgreSQL major version. -/
  | invalidVersion
  /-- This protocol requires read committed transactions. -/
  | unsupportedIsolation
  /-- Use a repository that records operation receipts. -/
  | receiptsRequired
  /-- The application requires synchronous acknowledgments. -/
  | durabilityConflict
  /-- Optimistic publication cannot establish exclusive turns. -/
  | exclusiveTurnsUnavailable
  /-- This adapter has no background recovery scheduler. -/
  | schedulerUnavailable
  /-- Choose a positive lifetime bound within the host limit. -/
  | invalidCapacity
  /-- Explicitly accept the host-local queue boundary with owner and rationale. -/
  | admissionLossUnaccepted
  /-- The connected server has a different major version. -/
  | serverVersion
  /-- The session default differs from the admitted isolation level. -/
  | transactionIsolation
  /-- The session did not apply the selected commit policy. -/
  | commitMode
  deriving BEq, Lean.ToJson

/-- A source-level binding. The application remains independently exportable. -/
structure Deployment where
  /-- Domain definitions and demands. -/
  application : Application
  /-- Facilities and boundary acceptance for this deployment only. -/
  infrastructure : Infrastructure

/-- Bind an application to an independently defined infrastructure declaration. -/
def realize (app : Application) (infra : Infrastructure) : Deployment := ⟨app, infra⟩

/-- Collect independent mismatches before solver work. Linking, serial workflow
admission and live deployment checks are additional gates. -/
def Deployment.diagnostics (d : Deployment) : List Gap :=
  let i := d.infrastructure
  let accepted := i.admission.acceptLoss?.any fun a =>
    !a.owner.trimAscii.isEmpty && !a.reason.trimAscii.isEmpty
  let needsFlush := d.application.repository matches .durableReceipts
  let checks : List (Gap × Bool) := [
    (.invalidIdentity, i.id.trimAscii.isEmpty || i.revision == 0 || i.revision >= 2^53),
    (.invalidVersion, i.storage.version == 0 || i.storage.version >= 2^53),
    (.unsupportedIsolation, i.storage.isolation != .readCommitted),
    (.receiptsRequired, !d.application.repository.receipts),
    (.durabilityConflict, needsFlush && i.storage.durability != .synchronous),
    (.exclusiveTurnsUnavailable, i.entities != .optimistic),
    (.schedulerUnavailable, i.processes != .serialReplay),
    (.invalidCapacity, i.admission.capacity == 0 || i.admission.capacity > admissionLimit),
    (.admissionLossUnaccepted, !accepted)]
  (checks.filter Prod.snd).map Prod.fst

/-- Exact nested model bytes preserve the application's independent digest.
The driver fingerprints the entire composition separately. -/
structure DeploymentSpec (M : Type) where
  /-- Versioned deployment protocol. -/
  profile : String
  /-- Binding and scoped acceptance. -/
  infrastructure : Infrastructure
  /-- Verified application model. -/
  program : M
  deriving Lean.ToJson

/-- Export only after deployment diagnostics, linking and verification succeed. -/
def Deployment.exportVerified (d : Deployment) : IO Unit := do
  let gaps := d.diagnostics
  unless gaps.isEmpty do
    throw (IO.userError s!"deployment blocked { (Lean.toJson gaps).compress }")
  if let some remote := d.infrastructure.cosmos? then
    let some module := d.application.entities.find? (·.root.id == remote.binding.subject.id)
      | throw (IO.userError "unknown remote root")
    let .declared entity _ := module.root | throw (IO.userError "expected declared remote entity")
    if let .error why := Realization.qualify ⟨entity.id, entity.revision⟩ Realization.remoteStore [remote.binding] then
      throw (IO.userError (Lean.toJson why).compress)
    unless module.creates.isEmpty && Get.validPartition remote.database &&
        Get.validPartition remote.container && 0 < remote.rows && remote.rows ≤ 1000 &&
        0 < remote.bytes && remote.bytes ≤ 8388608 do
      throw (IO.userError "unsupported remote creation, container or acquisition limit")
  let program ← d.application.verifiedModel
  IO.println (Lean.toJson (DeploymentSpec.mk deploymentProfile d.infrastructure program)).compress

end Cohesive.Infra
