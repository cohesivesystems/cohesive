import Cohesive.Relations.Rooted
import Cohesive.Syntax.Relation
import Cohesive.Relations.Batched

open Cohesive
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax

def Load := shape { id : text, reference : text }
def Stop := shape { id : text, loadId : text, sequence : integer }
def Line := shape { id : text, owner : text, pos : integer }
def Inputs := shape { loads : .collection Load, stops : .collection Stop, lines : .collection Line }
def Summary := shape { Id : text, Sequence : integer }
def Item := shape { Id : text }
def Document := shape { Id : text, Reference : text, Stops : .collection Summary, Lines : .collection Item }

def search : Rooted.Relation Inputs Document := relation Inputs {
  from l in loads key l.id
  select {
    Id := l.id, Reference := l.reference,
    Stops := collect {
      from s in stops key s.id
      where s.loadId == l.id
      orderBy s.sequence asc
      select { Id := s.id, Sequence := s.sequence }
    },
    Lines := collect {
      from i in lines key i.id
      where l.id == i.owner
      orderBy i.pos asc
      select { Id := i.id }
    }
  }
}

def inferred := relation Inputs {
  from l in loads key l.id
  select { Id := l.id, Reference := l.reference }
}

example : inferred.output = (shape { Id : text, Reference : text }) := rfl

def snapshot : Record Inputs :=
  ([("B", "empty", ()), ("A", "full", ()), ("C", "shared", ())],
   [("z", "A", 2, ()), ("a", "A", 2, ()), ("b", "A", -1, ()),
    ("a", "C", 9, ()), ("lost", "absent", 0, ())],
   [("two", "A", 2, ()), ("one", "A", 1, ())], ())

#guard search.eval snapshot matches .ok [
  ("B", "empty", [], [], ()),
  ("A", "full", [("b", -1, ()), ("a", 2, ()), ("z", 2, ())], [("one", ()), ("two", ())], ()),
  ("C", "shared", [("a", 9, ())], [], ())]
#guard search.eval ([("A", "", ()), ("A", "", ())], [], [], ()) matches .error _
#guard search.eval ([("A", "", ())], [("a","A",1,()), ("a","A",2,())], [], ()) matches .error _
#guard (search.projection.prepare snapshot).access == [.hash .text, .hash .text]

-- The same projection can be evaluated with indexed or reference joins.
example (db : Record Inputs) (pageSize : Nat) (h : 0 < pageSize) :
    (search.projection.prepare db).runBatched (search.root.read db) pageSize h =
      search.projection.applyAll db (search.root.read db) :=
  search.projection.indexed_exact db _ pageSize h

def wrongOwner := relation Inputs {
  from l in loads key l.id
  select { Stops := collect {
    from s in stops key s.id where s.loadId == l.reference
    orderBy s.sequence asc select { Id := s.id }
  } }
}

#guard wrongOwner.mapping "demo" 1 "test" matches .error _
def computed := relation Inputs {
  from l in loads key l.id
  select { Stops := collect {
    from s in stops key s.id where s.loadId == l.id
    orderBy s.sequence asc select { N := s.sequence + 1 }
  } }
}
#guard computed.mapping "demo" 1 "test" matches .error _

/-- error: expected projection 'Id', got 'Other' -/
#guard_msgs in
example : Rooted.Relation Inputs Item := relation Inputs {
  from l in loads key l.id select { Other := l.id }
}

/-- error: row 's' is not in scope -/
#guard_msgs in
example := relation Inputs { from l in loads key l.id select { Id := s.id } }

/-- error: duplicate query binding -/
#guard_msgs in
example := relation Inputs {
  from l in loads key l.id
  select { Stops := collect { from l in stops where l.id == l.id select { Id := l.id } } }
}

-- Emit the admitted plan and independent Lean decisions for the Rust differential test.
def main : IO Unit := do
  let plan ← IO.ofExcept (search.mapping "demo/search" 1 "test")
  plan.exportModel
  for db in [snapshot, ([], [], [], ()),
      ([("A","",())], [("\uE000","A",0,()), ("𐀀","A",0,())], [], ()),
      ([("A","",())], [("a","A",0,()), ("a","A",1,())], [], ()),
      ([("A","",()), ("A","",())], [], [], ())] do
    IO.println (encode Inputs db).compress
    match search.eval db with
    | .ok rows => IO.println (encodeValue (.collection Document) rows).compress
    | .error _ => IO.println "null"
