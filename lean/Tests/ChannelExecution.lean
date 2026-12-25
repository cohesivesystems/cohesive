import Cohesive.ChannelExecution

open Cohesive.Channel.Execution

-- Vary the outcome of reacquisition independently of the committed receipt.
def main : IO Unit := do
  for pending in [false, true] do
    for progress in [Progress.idle, .local, .redeliverable, .checkpoint] do
      for later in [false, true] do
        let steps := turn pending progress later
        IO.println (Lean.Json.mkObj [
          ("pending", Lean.toJson pending), ("progress", Lean.toJson progress),
          ("later", Lean.toJson later), ("steps", Lean.toJson steps)]).compress
