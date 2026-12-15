import Cohesive.Bridge.Import

/-- One host-validated transition request per invocation. -/
def main (args : List String) : IO UInt32 := do
  unless args == [] || args == ["--smt"] do
    IO.eprintln "usage: cohesive-check [--smt]"
    return 1
  let input ← (← IO.getStdin).readToEnd
  match Lean.Json.parse input >>= Cohesive.Bridge.analyze with
  | .ok (model, result) =>
    let response ← if args == ["--smt"] then do
      try
        pure (result.setObjVal! "smt" (← model.check))
      catch err =>
        IO.eprintln s!"activation/v1: SMT check failed: {err}"
        return 1
    else pure result
    IO.println response.compress
    return 0
  | .error reason => IO.eprintln s!"activation/v1: {reason}"; return 1
