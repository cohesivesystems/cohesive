import Examples.Shared.Carrier

/-- Export the coordinator contract or the verified carrier application. -/
def main (args : List String) : IO Unit := do
  match args with
  | ["protocol"] => IO.println (Lean.toJson (← IO.ofExcept Carrier.protocol)).compress
  | ["participant", name] => IO.println (Lean.toJson (← IO.ofExcept (Carrier.participant name))).compress
  | [] => (← IO.ofExcept Carrier.deployment).exportVerified
  | _ => throw (IO.userError "expected protocol or participant NAME")
