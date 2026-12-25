import Examples.Benchmark

/-! Inspect the existing fulfillment declaration without a deployment or a server. -/
open Cohesive.Portable Benchmark

/-- Print a complete graph or inspect a workflow’s sites or a command’s typed ports. -/
def main (args : List String) : IO Unit := do
  let graph ← IO.ofExcept service.interactions
  let result ← match args with
    | [] => pure (Lean.toJson graph)
    | ["fulfill"] => pure (Lean.toJson (graph.outgoing (.workflow fulfill)))
    | ["reserve"] => pure (Lean.toJson (graph.computation? (.transition takeStock)))
    | _ => throw (IO.userError "expected no arguments, 'fulfill' or 'reserve'")
  IO.println result.compress
