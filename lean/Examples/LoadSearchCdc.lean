import Examples.LoadSearch

/-- Export the checked change feed subscription for the database-enabled SDK. -/
def main : IO Unit := do
  IO.println (Lean.toJson (← IO.ofExcept LoadSearch.deployment)).compress
