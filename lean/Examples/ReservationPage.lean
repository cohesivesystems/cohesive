import Cohesive.Portable.Query
import Cohesive.Syntax.Workflow
import Examples.Demand

/-- Export the typed keyset query independently of storage and HTTP. -/
def main : IO Unit :=
  Fulfillment.seekLines.exportQuery "fulfillment/reservation-page" 1 location%
