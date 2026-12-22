import Examples.Tender

/-! Run the same choreography with a shared durable authority. The provider
is selected during export. The host resolves the named resource. -/
open Cohesive Cohesive.Portable

/-- Compile the tender for a local SQLite file or a PostgreSQL database. -/
def main (args : List String) : IO Unit := do
  let program ← IO.ofExcept ((Freight.tender.bind (·.compile)).mapError (Lean.toJson · |>.compress))
  let store : Wire.Runtime.SubscriptionStore ← match args with
    | [] => pure (.sqlite "tenders")
    | ["postgres"] | ["participants"] => pure (.postgres "tenders")
    | _ => throw (IO.userError "expected no argument, postgres or participants")
  let deployment ← IO.ofExcept (program.deploy store)
  let result ← IO.ofExcept <| if args == ["participants"] then
    deployment.withMailboxes [
      (Freight.broker, .sqlite "broker"),
      (Freight.carrier, .postgres "carrier"),
      (Freight.manager, .sqlite "pricing")]
    else pure deployment
  IO.println (Lean.toJson result).compress
