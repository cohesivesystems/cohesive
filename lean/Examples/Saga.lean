import Examples.Shared.LocalInfra

/-! Durable fulfillment with a committed stock reservation and a separate
line creation. A refused submission releases the line before returning stock. -/
namespace Benchmark
open Cohesive Cohesive.Portable Cohesive.Infra
open scoped Cohesive.WorkflowSyntax Cohesive.TransitionSyntax Cohesive.ExpressionSyntax

def ReleaseLine := enum "fulfillment/release-line-result" 1 {
  released => "Released", conflict => "AlreadyReleased"
}

/-- Refuse a second release. The saga must stop before returning stock twice. -/
def releaseLine : Transition Reservation Shape.nil ReleaseLine :=
  transition "fulfillment/release-line" 1 fun line _ => do
    require line.released == false else .conflict
    set released := true
    return .released

/-- Only committed steps register a correction. The last transaction
completes the saga or starts recovery. -/
def sagaFulfill : Workflow Request Outcome :=
  workflow "fulfillment/submit" 6 fun input => do
    require exists orderSummary(input.orderId) else .missing
    require exists stockSummary(input.sku) else .unknown
    require 1 <= input.quantity else .invalid
    saga do
      atomic .snapshot do
        require call takeStock(input.sku) { quantity := input.quantity } else abort .insufficient
      compensate do
        require call putBack(input.sku) { quantity := input.quantity } else abort .failed

      atomic .serializable do
        require absent byId(input.orderId) else abort .conflict
        require call recordLine(input.orderId) {
          orderId := input.orderId, sku := input.sku, quantity := input.quantity
        } else abort .conflict
      compensate atomic .readCommitted do
        require call releaseLine(input.orderId) {} else abort .failed

      atomic .serializable do
        require exists byId(input.orderId) else abort .failed
        require call submit(input.orderId) {} else abort .rejected
      return .reserved

/-- Keep the original reservation contract and expose one extra transition. -/
def sagaReservations : EntityModule :=
  let release : Command.Packed (.declared Reservation) := releaseLine
  let operations := List.append reservations.transitions [release]
  {reservations with transitions := operations}

def sagaService : Application := { serviceFor 20 sagaFulfill with
  entities := [orders, inventory, sagaReservations] }

def sagaInfra : Infrastructure := {localInfra with
  id := "fulfillment/saga"
  processes := .postgres database
  admission := { capacity := 1000 } }

end Benchmark

def main : IO Unit :=
  (Cohesive.Infra.realize Benchmark.sagaService Benchmark.sagaInfra).exportVerified
