import Examples.Shared.Classification

open Cohesive Cohesive.Portable Cohesive.Portable.InteractionGraph Restock
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax

private def states := shape { status : enumeration OrderStatus }
private def keepState := computation "orders/state" 3 (Transform.identity states)

#guard (computation "" 1 classifyDemand).lower.toOption.isNone
#guard (computation "bad" 0 classifyDemand).lower.toOption.isNone
#guard (computation "bad" (2^53) classifyDemand).lower.toOption.isNone
#guard (computation "bad" 1 (Transform.identity (.field "key" text (.field "key" text .nil)))).lower.toOption.isNone

private def cases (c : Computation.Definition i o) (inputs : List (Record i)) : IO Unit := do
  let spec ← IO.ofExcept c.lower
  let observations := inputs.map fun x =>
    (encode i x, (c.eval x).map (encode o))
  IO.println (Lean.Json.mkObj [("definition", Lean.toJson spec), ("examples", Lean.toJson observations)]).compress

def main : IO Unit := do
  cases classifier [("NONSTOCK", 10, ()), ("A", 9, ()), ("A", 10, ()),
    ("Å", 11, ()), ("max", 9223372036854775807, ()), ("min", -9223372036854775808, ())]
  cases keepState [(OrderStatus.member "draft", ()), (OrderStatus.member "submitted", ())]
