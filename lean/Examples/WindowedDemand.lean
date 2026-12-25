import Examples.Shared.WindowedDemand

/-- Export just the event-time operator for a local timeline. -/
def main : IO Unit := Restock.minuteDemand.exportComputation
