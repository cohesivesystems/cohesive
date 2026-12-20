import Examples.Shared.Saga
import Examples.Shared.MixedInfra

/-! The same workflow as Examples.Saga. Inventory and its command receipts
are owned by Cosmos. PostgreSQL owns orders, lines and the workflow journal. -/
open Cohesive.Infra Benchmark

/-- A coordinator can recover a remote decision only from its original receipt. -/
def mixedSaga := realize sagaService { mixedInfra with
  id := "fulfillment/mixed-saga"
  processes := .postgresWithReceipts database
  admission := sagaInfra.admission }

#guard mixedSaga.assurance.isOk
#guard !(realize sagaService mixedInfra).assurance.isOk
#guard !(realize sagaService { mixedSaga.infrastructure with processes := .postgres database }).assurance.isOk

def main : IO Unit := mixedSaga.exportVerified
