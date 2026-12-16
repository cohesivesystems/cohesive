import Examples.Shared.LocalInfra

/-! Compare the original fulfillment service with per-key inventory and
reservation serialization. Orders retain the default optimistic protocol. -/
open Cohesive Cohesive.Portable Cohesive.Infra

namespace Benchmark

def orderedService : Application := { service with
  revision := 19
  entities := [
    orders,
    { inventory with concurrency := .serialized },
    { reservations with concurrency := .serialized }] }

def orderedDeployment := realize orderedService { localInfra with
  id := "fulfillment/serialized"
  entities := .keyedTransactions }

#guard orders.concurrency == .optimistic
#guard (realize orderedService localInfra).diagnostics == [.serializedCommandsUnavailable]
#guard orderedDeployment.assurance.toOption.any fun ws =>
  (ws.filter (·.obligation.requirement == .«serialized-commands»)).map (·.obligation.subject.id) ==
    [InventoryItem.id, Reservation.id]

-- Revoking advisory locks affects only the stronger guarantee.
#guard (assess (· != .transactionLocks) .«serialized-commands»).map (·.missing) == some [.transactionLocks]
#guard (assess (· != .transactionLocks) .«durable-receipts»).map (·.missing) == some []

end Benchmark

def main : IO Unit := Benchmark.orderedDeployment.exportVerified
