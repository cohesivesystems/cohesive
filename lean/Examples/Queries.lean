import Examples.Shared.Queries

/-- Standalone order coverage artifact for local evaluation or SQL placement. -/
def main : IO Unit := Fulfillment.coverage.exportQuery
