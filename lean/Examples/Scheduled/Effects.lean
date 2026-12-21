import Examples.Shared.Shipping
import Cohesive.Portable.Schedule

open Cohesive.Portable.Schedule

/-- A transport timeout is ambiguous. Each receiver retains prior results by work key. -/
def shippingEffects : EffectPolicies where
  idempotency := .reuseResultByKey
  request := ⟨4, 250, 750, ["timeout", "unavailable"]⟩
  publication := ⟨2, 500, 1000, ["unavailable"]⟩
  compensation := ⟨3, 1000, 2000, ["timeout", "unavailable"]⟩

#guard ([1, 2, 3].map shippingEffects.request.delay) == [250, 500, 750]
#guard !({ shippingEffects.request with maxAttempts := 0 }).check.isOk

def main : IO Unit := do
  IO.println (← IO.ofExcept (compileEffects
    { Shipping.durable with revision := 3 } shippingEffects)).compress
