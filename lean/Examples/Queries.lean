import Cohesive.Portable.Query
import Cohesive.Syntax.Workflow
import Examples.Demand

/-- Standalone order coverage artifact for local evaluation or SQL placement. -/
def main : IO Unit :=
  Fulfillment.orderCoverage.exportQuery "fulfillment/order-coverage" 1 location%
