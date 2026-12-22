import Examples.OrderSplit

/-! Differential cases for the whole migration. A failed extent yields no result. -/
open Cohesive OrderSplit

private def compare (db : Record Sales) : IO Unit := do
  let expected := (Migration.evalAll destinations db).toOption
  IO.println (Lean.toJson (encode Sales db, expected)).compress

#eval show IO Unit from do
  compare fixture
  compare ([], [], [], ())
  compare (fixture.1, [], fixture.2.2)
  compare (fixture.1 ++ [("20", "17", "Ada", ())], fixture.2)
  compare ([("17", " ", "Grace", ())], [], [], ())
  compare (fixture.1, fixture.2.1, [("A", "Atlas", ())], ())
  compare (fixture.1, fixture.2.1 ++ [("z", "20", 3, "A", ())], fixture.2.2)
  compare (fixture.1, fixture.2.1 ++ [("a", "17", 4, "B", ())], fixture.2.2)
  compare (fixture.1, [], [("A", "Atlas", ()), ("A", "Atlas", ())], ())
  compare (fixture.1 ++ [("20", "22", "Ada", ())], fixture.2)
