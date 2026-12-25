import Examples.Shared.LocalInfra

/-! Reserve stock, then submit the order and create its line together.
If the second transaction aborts, explicitly release the committed stock. -/
namespace Benchmark
open Cohesive Cohesive.Portable Cohesive.Infra
open scoped Cohesive.WorkflowSyntax

/-- Two independent commits with a terminal compensation path. -/
def scopedFulfill : Workflow Request Outcome :=
  workflow "fulfillment/submit" 5 fun input => do
    require exists orderSummary(input.orderId) else .missing

    atomic .snapshot do
      require 1 <= input.quantity else abort .invalid
      require exists stockSummary(input.sku) else abort .unknown
      require call takeStock(input.sku) { quantity := input.quantity } else abort .insufficient

    atomic .serializable do
      require call recordLine(input.orderId) {
        orderId := input.orderId, sku := input.sku, quantity := input.quantity
      } else abort .conflict
      require exists byId(input.orderId) else abort .failed
      require call submit(input.orderId) {} else abort .rejected
    else reason => do
      require call putBack(input.sku) { quantity := input.quantity } else .failed
      return reason

    require exists submitted { orderId := input.orderId } else .failed
    return .reserved

end Benchmark

def main : IO Unit :=
  (Cohesive.Infra.realize (Benchmark.serviceFor 18 Benchmark.scopedFulfill) Benchmark.localInfra).exportVerified
