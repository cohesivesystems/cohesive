import Examples.Benchmark

/-! Inspect the existing fulfillment declaration without a deployment or a server. -/
open Cohesive.Portable Benchmark

/-- Print a complete graph or just the outbound sites of the fulfillment workflow. -/
def main (args : List String) : IO Unit := do
  let graph ← IO.ofExcept service.interactions
  let result ← match args with
    | [] => pure (Lean.toJson graph)
    | ["fulfill"] => pure (Lean.toJson (graph.outgoing (.workflow fulfill)))
    | _ => throw (IO.userError "expected no arguments or 'fulfill'")
  IO.println result.compress
