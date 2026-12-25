import Examples.Shared.WindowedDemand

open Cohesive Cohesive.Portable Restock
open scoped Cohesive.ExpressionSyntax

private abbrev History := InteractionGraph.Computation.Stateful.Timeline Totals

private def input (sku : String) (qty ms : Int) : Record ReservedAt.fields :=
  row{ sku := sku, quantity := qty, occurredMs := ms }

private def check : Except String Bool := do
  let (t, _, _) ← minuteDemand.observe {} (input "A" 6 59999)
  let (t, _, next) ← minuteDemand.observe t (input "A" 5 60000)
  let (t, _) ← t.advanceTo 64999
  let (t, result, _) ← minuteDemand.observe t (input "A" 4 0)
  let (t, progress) ← t.advanceTo 65000
  let (t, _, late) ← minuteDemand.observe t (input "A" 12 1)
  let (t, _, accepted) ← minuteDemand.observe t (input "A" 5 60001)
  return next.startMs? == some 60000 && result == some ("A", 10, true, ()) &&
    progress.evicted == 1 && late.late && late.active == 1 && accepted.output?.isSome &&
    t.cells.size == 1 && (t.advanceTo 64999).toOption.isNone
#guard check.toOption == some true
#guard (minuteDemand.observe {} (input "A" 1 (-1))).toOption.isNone
#guard (minuteDemand.observe {} (input "A" 1 Int64.maxValue.toInt)).toOption.isNone
#guard (minuteDemand.tumbling (path% occurredMs) 0).lower.toOption.isNone
#guard (minuteDemand.tumbling (path% occurredMs) 1 (2^63-1)).lower.toOption.isNone
#guard (minuteDemand.advance {} (input "A" 1 0)).toOption.isNone
#guard (({} : History).advanceTo (2^63)).toOption.isNone

private def fixture (grace : Nat) : IO Unit := do
  let op := minuteDemand.tumbling (path% occurredMs) 60000 grace
  let mut history : History := {}
  let mut instructions := #[]
  let mut results := #[]
  for entry in ([ .inl (input "A" 6 59999), .inl (input "B" 2 0), .inl (input "A" 7 60000),
      .inr 60000, .inl (input "A" 4 59000), .inr 64999, .inl (input "B" 9 1),
      .inr 65000, .inr 65000, .inl (input "A" 100 0), .inl (input "A" 3 61000),
      .inr 125000, .inl (input "C" 5 70000), .inl (input "A" 1 125000) ] :
      List (Sum (Record ReservedAt.fields) Nat)) do
    match entry with
    | .inl row =>
      let (t, _, result) ← IO.ofExcept (op.observe history row)
      history := t
      instructions := instructions.push (Wire.WindowUpdate.input ⟨ReservedAt.fields, row⟩)
      results := results.push result
    | .inr ms =>
      let (t, result) ← IO.ofExcept (history.advanceTo ms)
      history := t
      instructions := instructions.push (.watermarkMs ms)
      results := results.push result
  IO.println (Lean.Json.mkObj [("definition", Lean.toJson (← IO.ofExcept op.lower)),
    ("timeline", Lean.toJson instructions), ("expected",Lean.toJson results)]).compress

def main : IO Unit := do
  fixture 0
  fixture 5000
