import Examples.Picking

/-! Exercise the same catalog as the HTTP view in the Lean editor.
Each source supplies logical records, including its synthetic key and scope. -/
namespace Picking
open Cohesive
open scoped Cohesive.RelationSyntax

private def warehouse (units : Int) : db.Snapshot := ⟨(
  [("ticket", "local", "a", "X", 7, ())],
  [("a", "local", Remainder.Status.member "packed", false, 2, 0, 0, ())],
  [("1", "local", "first", "a", "part", 1, ()),
   ("2", "local", "second", "a", "part", 1, ())],
  [("stock", "local", "X", "part", units, ())], ())⟩

-- A stock check on individual lines would incorrectly admit the second case.
example : (runQuery result (warehouse 2) "local" { location := "X" }) =
    .ok [([("a", 7, ())], ())] := rfl
example : (runQuery result (warehouse 1) "local" { location := "X" }) =
    .ok [([], ())] := rfl
example : (runQuery result (warehouse 2) "local" { location := "Y" }) =
    .ok [([], ())] := rfl

#eval IO.ofExcept (extend Remainder.deployment).checkLinks

end Picking
