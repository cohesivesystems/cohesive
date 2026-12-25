import Examples.Shared.RunningDemand

open Cohesive Cohesive.Portable Restock Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.RelationSyntax

-- No partial checkpoint, even if the final exact answer fits again.
private def overflow := stateful "test/intermediate" 1 StockReserved.fields Totals
  (path% sku) row{ sku := "", units := 1 }
  (step% { sku := input.sku, units := (state.units + input.quantity) - 1 })
  (Transform.identity Totals)

#guard (overflow.step overflow.initial ("A", 9223372036854775807, ())).toOption.isNone
#guard ({ runningDemand with initial := ("", 9223372036854775808, ()) }).lower.toOption.isNone

private def cases (op : InteractionGraph.Computation.Stateful i s o) (xs : List (Record i)) : IO Unit := do
  let mut cells := {}
  let mut examples := #[]
  for x in xs do
    let key := op.key.read x
    let input := encode i x
    match op.advance cells x with
    | .error _ => examples := examples.push (Lean.Json.mkObj [("input",input), ("failed",.bool true)])
    | .ok (updated, output) =>
      cells := updated
      let some state := cells.get? key | throw (IO.userError "missing state")
      examples := examples.push (Lean.Json.mkObj [
        ("input",input), ("key",.str key), ("state",encode s state),
        ("output", Lean.toJson (output.map (encode o)))])
  IO.println (Lean.Json.mkObj [("definition",Lean.toJson (← IO.ofExcept op.lower)),
    ("examples",.arr examples)]).compress

def main : IO Unit := do
  cases runningDemand [("A",6,()), ("β",9,()), ("A",4,()), ("β",2,()),
    ("A",9223372036854775807,()), ("A",2,()), ("C",-9223372036854775808,()), ("C",-1,())]
  cases overflow [("A",9223372036854775807,()), ("A",1,())]
