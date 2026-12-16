import Examples.Shared.LocalInfra

/-! Require durable acceptance in the application. Bind the dispatcher and its
journal to the provisioned PostgreSQL coordinator in the deployment. -/
open Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax

def journalInfra : Infrastructure := { localInfra with
  id := "fulfillment/durable"
  revision := 2
  placements := [
    store InventoryItem (.postgres database) (partitionBy := .field (path% sku)),
    store Reservation (.postgres database)
      (partitionBy := .pair (.fixed "line") (.pair (.field (path% partition)) (.field (path% id))))]
  processes := .postgres database
  admission := { capacity := 1000 } }

def durableFulfillment := realize durableService journalInfra

#guard durableFulfillment.diagnostics.isEmpty
-- An explicit coordinator binding keeps the same atomic journal boundary.
#guard (realize durableService { journalInfra with placements := [
  store Reservation (.postgres database) (partitionBy := .fixed "local")] }).assurance.isOk
-- A stronger target may also host workflows that permit admission loss.
#guard (realize service journalInfra).diagnostics.isEmpty
#guard (realize durableService localInfra).diagnostics ==
  [.workflowDurabilityUnavailable ⟨durableFulfill.id, durableFulfill.revision⟩]
#guard (realize (serviceFor 6 { durableFulfill with revision := 4, recovery := .restartAttempt })
  journalInfra).diagnostics == [.unsupportedAttemptPolicy ⟨durableFulfill.id, 4⟩]
#guard (realize durableService { journalInfra with processes := .postgresJournal "other" }).diagnostics ==
  [.schedulerUnavailable]
#guard (realize durableService { journalInfra with admission := localInfra.admission }).diagnostics ==
  [.schedulerUnavailable]
#guard (realize service { localInfra with admission := { capacity := 1000 } }).diagnostics ==
  [.admissionLossUnaccepted]

def main : IO Unit := durableFulfillment.exportVerified
