import Examples.Migration

/-! Each expected result is produced by Lean's independent typed relation
evaluator. The runtime consumes the lowered projection and raw snapshots. -/
open Cohesive SalesMigration

private def compare (db : Record Sales) : IO Unit := do
  let expected := match upgrade.eval db with
    | .error _ => Lean.Json.null
    | .ok rows => encodeValue (.collection Summary) rows
  IO.println (Lean.toJson (encode Sales db, expected)).compress

#eval show IO Unit from do
  compare fixture
  compare ([], [], [], ())
  compare (fixture.1, [], fixture.2.2)
  compare (fixture.1, fixture.2.1, [], ())
  compare (fixture.1 ++ fixture.1, fixture.2)
  compare ([], [("C", "R", ()), ("C", "S", ())], [], ())
  compare ([("  ", "C", ())], fixture.2)
  compare ([("19", "D", ()), ("17", "C", ())], [("D", "S", ()), ("C", "R", ())],
    [("R", "WEST", ()), ("S", "SOUTH", ())], ())
