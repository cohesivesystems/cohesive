import Examples.Tender

/-! Run the same choreography with a shared durable authority. The provider
is selected during export. The host resolves the named resource. -/
open Cohesive Cohesive.Portable

/-- Compile the tender for a local SQLite file or a PostgreSQL database. -/
def main (args : List String) : IO Unit := do
  let program ← IO.ofExcept ((Freight.tender.bind (·.compile)).mapError (Lean.toJson · |>.compress))
  let store : Wire.Runtime.SubscriptionStore ← match args with
    | [] => pure (.sqlite "tenders")
    | ["postgres"] => pure (.postgres "tenders")
    | _ => throw (IO.userError "expected no argument or postgres")
  IO.println (Lean.toJson (← IO.ofExcept (program.deploy store))).compress
