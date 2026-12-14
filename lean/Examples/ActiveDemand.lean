import Cohesive.Portable.Query
import Cohesive.Syntax.Workflow
import Examples.Demand

/-- Group active reservations for one order and keep SKUs meeting the minimum. -/
def main : IO Unit :=
  Fulfillment.activeDemand.exportQuery "fulfillment/active-demand" 1 location%
