import Examples.Shared.LocalInfra

/-! A serial workflow with a read before a carrier request, a second
suspension to publish its receipt and ordinary commands after resumption. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace Carrier

/-- A quote has no inventory or shipment side effects. -/
def quoteRequest : Workflow.Request where
  contract := ⟨"carrier/quote", 1⟩
  receipt := ⟨"carrier/quote-receipt", 1⟩
  scope := "quote"
  accepted := "quoted"
  refused := "unavailable"

def quoted : IR.Process.Ref := ⟨"carrier/quoted", 1⟩

def process : Workflow Benchmark.Request Outcome :=
  workflow "fulfillment/carrier" 1 fun input => do
    require exists orderSummary(input.orderId) else .missing
    require exists stockSummary(input.sku) else .unknown
    require 1 <= input.quantity else .invalid
    require exists byId(input.orderId) else do
      let ticket ← request quoteRequest else fail .failed
      emit quoted ticket
      require call takeStock(input.sku) { quantity := input.quantity } else .insufficient
      require call submit(input.orderId) {} else do
        require call putBack(input.sku) { quantity := input.quantity } else .failed
        return .rejected
      return .reserved
    return .conflict

def durable := { process with durability := .required }
def deployment := realize (serviceFor 23 durable) { localInfra with
  id := "fulfillment/carrier-deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
end Carrier

def main : IO Unit := Carrier.deployment.exportVerified
