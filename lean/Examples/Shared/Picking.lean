import Cohesive.Portable

open Cohesive Cohesive.Portable
open scoped Cohesive.Entity Cohesive.TransitionSyntax Cohesive.ExpressionSyntax

namespace Fulfillment

/-- One local picking slot per SKU. Assignment is an independent entity commit. -/
def PickSlot := entitySchema "fulfillment/pick-slot" 1 {
  sku : text, partition : text, orderId : text, units : integer
} identifiedBy sku partitionedBy partition

def PickUnits : Refinement where
  id := "fulfillment/pick-units"
  revision := 1
  code := "pick.units"
  message := "Supply a positive number of units."
  bounds := .range 1 Int32.maxValue.toInt

open scoped Cohesive.Schema in
def Assignment := schema { orderId : text, units : PickUnits }

def AssignmentResult := enum "fulfillment/assignment" 1 {
  assigned => "Assigned", occupied => "Occupied"
}

/-- A second caller cannot overwrite an existing assignment. -/
def assign : Transition PickSlot Assignment AssignmentResult :=
  transition "fulfillment/assign" 1 fun slot cmd => do
    require slot.units == 0 else .occupied
    set orderId := cmd.orderId
    set units := cmd.units
    return .assigned

open scoped Cohesive.Schema in
def PackLine := schema { orderId : text, units : PickUnits, capacity : PickUnits }

def LineResult := enum "fulfillment/line-result" 1 {
  packed => "Packed", occupied => "Occupied", full => "Full"
}

/-- Add a single reservation to its order's slot. The incoming per-slot limit
bounds the new total and the subtraction keeps the guard safe. -/
def packLine : Transition PickSlot PackLine LineResult :=
  transition "fulfillment/pack-line" 1 fun slot cmd => do
    require slot.units == 0 || slot.orderId == cmd.orderId else .occupied
    require slot.units <= cmd.capacity - cmd.units else .full
    set orderId := cmd.orderId
    set units := slot.units + cmd.units
    return .packed

def pickSummary := query PickSlot "fulfillment/pick-summary" 1 {
  select { orderId := entity.orderId, units := entity.units }
}

def picks := entityModule PickSlot {
  invariant := transitionExpr% 0 <= entity.units && entity.units <= lit(Int32.maxValue.toInt)
  seeds := [
    row{ sku := "X", partition := "west", orderId := "", units := 0 },
    row{ sku := "Y", partition := "west", orderId := "", units := 0 }]
  transitions := [assign, packLine]
  queries := [pickSummary]
}

end Fulfillment
