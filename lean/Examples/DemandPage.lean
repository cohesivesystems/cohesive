import Cohesive.Portable.Query
import Cohesive.Syntax.Workflow
import Examples.Demand

/-- Page demand totals after filtering active lines and applying the group threshold. -/
def main : IO Unit :=
  Fulfillment.seekDemand.exportQuery "fulfillment/demand-page" 1 location%
