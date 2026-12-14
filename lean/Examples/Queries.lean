import Cohesive.Portable.Query
import Cohesive.Syntax.Workflow
import Examples.Demand

/-- Standalone order coverage artifact for the in-memory query runner. -/
def main : IO Unit :=
  Fulfillment.orderCoverage.exportQuery "fulfillment/order-coverage" 1 location%
