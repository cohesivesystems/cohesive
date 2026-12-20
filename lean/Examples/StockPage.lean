import Cohesive.Portable.Query
import Cohesive.Syntax.Workflow
import Examples.Demand

/-- List active reservations with optional stock, continuing after a quantity and line ID. -/
def main : IO Unit :=
  Fulfillment.seekStockLines.exportQuery "fulfillment/stock-page" 1 location%
