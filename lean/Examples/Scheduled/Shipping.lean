import Examples.Shared.Shipping
import Cohesive.Portable.Schedule

open Cohesive.Portable.Schedule

-- Enumerate every complete trace of the finite profile. An undersized
-- bound fails the fixture generator instead of silently omitting a trace.
private def traces (path : List Observation) (phases : List Phase) (p : Phase) :
    Nat → Except String (List (List Observation × List Phase))
  | 0 => throw "schedule trace exceeded bound"
  | fuel + 1 => do
    let seen := phases ++ [p]
    if (edges p).isEmpty then return [(path, seen)]
    let mut results := []
    for (e, _) in edges p do
      let input := path ++ [e]
      let some next := replay input | throw "invalid reference trace"
      results := results ++ (← traces input seen next fuel)
    return results

/-- Export the schedule or generate all reference traces for the adapter tests. -/
def main (args : List String) : IO Unit := do
  if args == ["fixtures"] then
    IO.println (Lean.toJson (← IO.ofExcept (traces [] [] .request 6))).compress
  else
    IO.println (← IO.ofExcept (compile Shipping.durable)).compress
