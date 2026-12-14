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

def pickSummary := query PickSlot "fulfillment/pick-summary" 1 {
  select { orderId := entity.orderId, units := entity.units }
}

def picks : EntityModule where
  schema := PickSlot.schema
  root := PickSlot
  invariant := transitionExpr% 0 <= entity.units && entity.units <= expr(.lit Int32.maxValue.toInt)
  seeds := [("X", "west", "", 0, ()), ("Y", "west", "", 0, ())]
  transitions := [assign]
  queries := [pickSummary]

end Fulfillment
