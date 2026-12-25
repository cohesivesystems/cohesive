import Examples.Shared.RunningDemand

/-! Reservation time is a source fact. Neither the database clock nor an
occurrence ID establishes the event time or the completeness frontier. -/
namespace Restock
open Cohesive Cohesive.Portable Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.RelationSyntax Cohesive.TransitionSyntax

/-- Reservation facts expressed in milliseconds on a common source clock. -/
def ReservedAt := event "restock/reserved-at" 1 {
  sku : text, quantity : integer, occurredMs : integer
}

/-- A minute per SKU, with five seconds for delayed observations. -/
def minuteDemand :=
  (stateful "restock/minute-demand" 1 ReservedAt.fields Totals
    (path% sku)
    row{ sku := "", units := 0 }
    (step% { sku := input.sku, units := state.units + input.quantity })
    runningDemand.result).tumbling (path% occurredMs) (widthMs := 60000) (allowedLatenessMs := 5000)

end Restock
