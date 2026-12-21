import Examples.Shared.Classification

/-- Publish just the operator used by the durable Restock flow. -/
def main : IO Unit := Restock.classifier.exportComputation
