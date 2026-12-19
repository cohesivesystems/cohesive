import Cohesive.Relations.Rooted
import Cohesive.Syntax.Relation
import Cohesive.Relations.Indexed

/-! Compare nullable chains, shared prefixes and key-only children with the runtime. -/
open Cohesive
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax

def Load := shape { id : text, unitId : .nullable .text }
def UnitRow := shape { id : text, kindId : text }
def Named := shape { id : text, name : text }
def Item := shape { id : text, owner : text }
def Inputs := shape {
  loads : .collection Load, units : .collection UnitRow, kinds : .collection Named,
  profiles : .collection Named, items : .collection Item
}
def Document := shape {
  Id : text, Kind : .nullable .text, Profile : .nullable .text,
  Items : .collection (shape { Id : text })
}

def search : Rooted.Relation Inputs Document := relation Inputs {
  from l in loads key l.id
  select {
    Id := l.id,
    Kind := lookup optional u in units key u.id via l.unitId select
      lookup optional k in kinds key k.id via u.kindId select k.name,
    Profile := lookup optional u in units key u.id via l.unitId select
      lookup optional p in profiles key p.id via u.id select p.name,
    Items := collect {
      from i in items key i.id where i.owner == l.id select { Id := i.id }
    }
  }
}

def snapshot (units : List (Record UnitRow)) : Record Inputs := (
  [("A", some "x", ()), ("B", none, ()), ("C", some "y", ())],
  units, [("x", "Van", ())], [("x", "Hidden", ()), ("y", "Public", ())],
  [("z", "A", ()), ("a", "A", ())], ())

def sample := snapshot [("y", "x", ())]

-- The existing profile for x must not leak through an absent unit.
#guard search.eval sample matches .ok [
  ("A", none, none, [("a", ()), ("z", ())], ()), ("B", none, none, [], ()),
  ("C", some "Van", some "Public", [], ())]
#guard (search.projection.prepare sample).run ("A", some "x", ()) matches
  .ok ("A", none, none, [("a", ()), ("z", ())], ())
#guard search.eval (snapshot [("x", "", ())]) matches .error _

def main : IO Unit := do
  let plan ← IO.ofExcept (search.mapping "demo/paths" 1 "test")
  plan.exportModel
  for db in [sample, snapshot [], snapshot [("x", "x", ()), ("y", "x", ())],
      snapshot [("x", "missing", ())], snapshot [("x", "x", ()), ("x", "x", ())]] do
    IO.println (encode Inputs db).compress
    match search.eval db with
    | .ok rows => IO.println (encodeValue (.collection Document) rows).compress
    | .error _ => IO.println "null"
  -- Reverse the benchmark's provider order to exercise a MongoDB prefix
  -- followed by PostgreSQL and MongoDB leaves in the same plan.
  plan.exportBackfill [
    search.postgres (path% loads) "ops" "loads",
    search.postgres (path% items) "ops" "items",
    search.postgres (path% kinds) "ops" "kinds"
  ] 2 100 [
    search.mongo (path% units) "directory" "units" [("id", "_id")],
    search.mongo (path% profiles) "directory" "profiles" [("id", "_id")]
  ] (dependencies := .indexed .reliableBothImages .grouped) (concurrentReads := 2)
  let source : Path Inputs (.collection UnitRow) := path% units
  let edit : Rooted.Change UnitRow := .update ("y", "x", ()) ("y", "z", ())
  IO.println (Lean.toJson (← IO.ofExcept (edit.toWire source), ← IO.ofExcept (plan.impact source edit))).compress
  let leaf : Path Inputs (.collection Named) := path% kinds
  let move : Rooted.Change Named := .update ("x", "Van", ()) ("z", "Van", ())
  IO.println (Lean.toJson (← IO.ofExcept (move.toWire leaf), ← IO.ofExcept (plan.impact leaf move))).compress
