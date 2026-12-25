import Examples.Shared.Shipping
import Cohesive.Portable.Schedule

/-- A version-only upgrade for the signal-wait migration test. -/
def main : IO Unit := do
  IO.println (← IO.ofExcept (Cohesive.Portable.Schedule.compile
    { Shipping.durable with revision := 2 })).compress
