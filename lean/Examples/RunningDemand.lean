import Examples.Shared.RunningDemand

/-- Export the operator without selecting any storage or channel. -/
def main : IO Unit := Restock.runningDemand.exportComputation
