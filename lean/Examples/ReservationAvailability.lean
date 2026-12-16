import Cohesive.Portable.Query
import Cohesive.Syntax.Workflow
import Examples.Availability

/-- The same scoped lookup can be bound to different physical deployments. -/
def main : IO Unit :=
  Fulfillment.availability.plan.exportQuery "fulfillment/reservation-availability" 1 location%
