import Examples.Shared.Queries

/-- Group active reservations for one order and keep SKUs meeting the minimum. -/
def main : IO Unit := Fulfillment.demand.exportQuery
