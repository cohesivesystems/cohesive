import Cohesive.Relations.Rooted
import Cohesive.Syntax.Relation
import Cohesive.Relations.Indexed

/-! Null, absent and present references over a table in the publication database. -/
open Cohesive
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax

def Load := shape { id : text, carrierId : .nullable .text }
def Carrier := shape { id : text, name : text }
def Inputs := shape { loads : .collection Load, carriers : .collection Carrier }
def Document := shape { Id : text, CarrierName : .nullable .text }

def search : Rooted.Relation Inputs Document := relation Inputs {
  from l in loads key l.id
  select {
    Id := l.id,
    CarrierName := lookup optional c in carriers key c.id via l.carrierId select c.name
  }
}

def sample : Record Inputs := (
  [("A", some "shared", ()), ("B", none, ()), ("C", some "late", ())],
  [("shared", "Express", ())], ())

#guard search.eval sample matches .ok [
  ("A", some "Express", ()), ("B", none, ()), ("C", none, ())]
#guard search.eval ([("A", some "", ())], [], ()) matches .error _
#guard search.eval (sample.1, sample.2.1 ++ sample.2.1, ()) matches .error _
#guard (search.projection.prepare sample).run ("B", none, ()) matches .ok ("B", none, ())

def main : IO Unit := do
  let m ← IO.ofExcept (search.mapping "load/carrier" 1 "test")
  let root := search.postgres (path% loads) "ops" "loads" [("carrierId", "carrier_id")]
  let target := search.postgres (path% carriers) "ops" "carriers"
  let remote := search.mongo (path% carriers) "dir" "directory" [("id", "_id")]
  for tables in [[root], [root, target, target], [root, { target with domain := "other" }]] do
    if (m.backfill tables 3 2).isOk then throw (IO.userError "invalid table assignment admitted")
  for width in [0, 2^32] do
    if (m.backfill [root, target] 3 2 (concurrentReads := width)).isOk then
      throw (IO.userError "invalid concurrency admitted")
  if (m.backfill [root, target] 3 2 [remote]).isOk then
    throw (IO.userError "dual assignment admitted")
  m.exportBackfill [root, target] 3 2
  m.exportBackfill [root, target] 3 2 (dependencies := .grouped)
  m.exportBackfill [root, target] 3 2 (dependencies := .indexed .reliableBothImages .grouped)
  IO.println (encode Inputs sample).compress
  IO.println (encodeValue (.collection Document) (← IO.ofExcept (search.eval sample))).compress
