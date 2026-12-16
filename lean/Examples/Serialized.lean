import Examples.Shared.LocalInfra

/-! Compare the original fulfillment service with per-key inventory and
reservation serialization. Orders retain the default optimistic protocol. -/
open Cohesive Cohesive.Portable Cohesive.Infra

namespace Benchmark

def orderedService : Application := { service with
  revision := 4
  entities := [
    orders,
    { inventory with turns := .serialized },
    { reservations with turns := .serialized }] }

def orderedDeployment := realize orderedService { localInfra with
  id := "fulfillment/serialized"
  entities := .keyedTransactions }

#guard (realize orderedService localInfra).diagnostics == [.serializedTurnsUnavailable]
#guard orderedDeployment.assurance.toOption.any fun ws =>
  (ws.filter (·.obligation.requirement == .«serialized-turns»)).map (·.obligation.subject.id) ==
    [InventoryItem.id, Reservation.id]

-- Revoking advisory locks affects only the stronger guarantee.
#guard (assess (· != .transactionLocks) .«serialized-turns»).map (·.missing) == some [.transactionLocks]
#guard (assess (· != .transactionLocks) .«durable-receipts»).map (·.missing) == some []

end Benchmark

def main : IO Unit := Benchmark.orderedDeployment.exportVerified
