import Cohesive.Portable.Definitions

/-! Round-trip the Rust index through the actual Lean declarations. -/
open Lean Cohesive.Portable.IR

def main : IO Unit := do
  let text ← (← IO.getStdin).getLine
  let data ← IO.ofExcept (Json.parse text)
  let pins : List DefinitionPin ← IO.ofExcept (fromJson? data)
  IO.println (toJson pins).compress
