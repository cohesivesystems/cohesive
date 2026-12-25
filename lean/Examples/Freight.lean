import Examples.Shared.Freight

open Freight

/-- Emit the local request profile for the matching Rust example. -/
def main (args : List String) : IO Unit := do
  let op ← match args with
    | ["deferred"] => pure insertStop
    | ["inline"] => pure insertMeasured
    | _ => throw (IO.userError "expected inline or deferred")
  IO.println (← op.verified "west" Freight.invariant seed).compress
