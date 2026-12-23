import Examples.Shared.LocalInfra

/-! Fulfill one order on one authority. A refused submission rolls back
the stock reservation, so this version needs no compensating release. -/
namespace Benchmark
open Cohesive Cohesive.Portable Cohesive.Infra
open scoped Cohesive.WorkflowSyntax

/-- Successful returns commit. Explicit aborts return the declared outcome
without publishing the tentative order, stock, reservation or receipts. -/
def atomicFulfill : Workflow Request Outcome :=
  Workflow.atomic .serializable <|
    workflow "fulfillment/submit" 4 fun input => do
      require exists orderSummary(input.orderId) else .missing
      require exists stockSummary(input.sku) else .unknown
      require 1 <= input.quantity else .invalid
      require call takeStock(input.sku) { quantity := input.quantity } else abort .insufficient
      require call submit(input.orderId) {} else abort .rejected
      require call recordLine(input.orderId) {
        orderId := input.orderId, sku := input.sku, quantity := input.quantity
      } else abort .conflict
      require exists byId(input.orderId) else abort .failed
      require exists submitted { orderId := input.orderId } else abort .failed
      return .reserved

/-- Expose the usual HTTP and JSON Lines bindings over this process. -/
def atomicService := serviceFor 18 atomicFulfill

open Cohesive.Storage

/-- Capture the exact published fact even when the outer workflow can still
abort. Delivery runs independently after the transaction commits. -/
def reservationHistory := materialize (events StockReserved from takeStock) {
  identity := .occurrence
  maintenance := .asynchronous .eventual
}

def atomicDeployment := realize atomicService { localInfra with
  streamStores? := some [{ view := reservationHistory }] }

end Benchmark

def main : IO Unit :=
  Benchmark.atomicDeployment.exportVerified
