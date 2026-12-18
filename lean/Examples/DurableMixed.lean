import Examples.Shared.MixedInfra

/-! Keep the Aspire First placement. Change the application requirement and
the recovery protocol together. This deployment never accepts queue loss. -/
open Cohesive.Infra Benchmark

def durableMixed := realize durableService { mixedInfra with
  id := "fulfillment/durable-mixed"
  processes := .postgresWithReceipts database
  admission := { capacity := 1000 } }

#guard durableMixed.diagnostics.isEmpty
#guard durableMixed.assurance.isOk
#guard (realize durableService mixedInfra).diagnostics ==
  [.workflowDurabilityUnavailable ⟨durableFulfill.id, durableFulfill.revision⟩]
#guard (realize durableService { durableMixed.infrastructure with processes := .postgres database }).diagnostics ==
  [.schedulerUnavailable]
#guard (realize durableService { durableMixed.infrastructure with admission := localInfra.admission }).diagnostics ==
  [.schedulerUnavailable]
#guard !(realize durableService { durableMixed.infrastructure with resources := [.postgres database] }).assurance.isOk

def main : IO Unit := durableMixed.exportVerified
