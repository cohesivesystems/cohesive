import Examples.LoadSearch

/-- Export the checked deployment or inspect the compiler's per-input decisions. -/
def main (args : List String) : IO Unit := do
  match args with
  | [] | ["subscription"] => IO.println (Lean.toJson (← IO.ofExcept LoadSearch.deployment)).compress
  | ["streams"] => IO.println (← IO.ofExcept LoadSearch.changes.streamRefs).compress
  | ["channels"] =>
    IO.println (Lean.toJson (← IO.ofExcept (LoadSearch.changes.channels LoadSearch.capture))).compress
  | _ => throw (IO.userError "expected streams, channels, subscription or no argument")
