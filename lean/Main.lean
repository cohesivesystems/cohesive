import Cohesive.Import

/-- One host-validated transition request per invocation. -/
def main : IO UInt32 := do
  let input ← (← IO.getStdin).readToEnd
  match Lean.Json.parse input >>= Cohesive.Bridge.analyze with
  | .ok result => IO.println result.compress; return 0
  | .error reason => IO.eprintln s!"activation/v1: {reason}"; return 1
