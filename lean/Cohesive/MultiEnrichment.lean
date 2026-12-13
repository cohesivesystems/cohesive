import Cohesive.Enrichment

namespace Cohesive

/-- Each collection reads a single typed relation. Its predicate and projection
can observe the source and a matching row, never sibling results. -/
inductive EnrichmentField (source catalog : Shape) : Contract → Type where
  | value : Expr source .nil k → EnrichmentField source catalog k
  | gather : Path catalog (.collection l) → Expr source l flag → Project source l item →
      EnrichmentField source catalog (.collection item)

/-- A catalog is an ordinary record with named, collection-valued fields. -/
abbrev MultiEnrichment (source catalog target : Shape) :=
  Projection (EnrichmentField source catalog) target

namespace MultiEnrichment

def evaluate (db : Record c) (x : Record s) : EnrichmentField s c k → Value k
  | .value v => v.eval x ()
  | .gather rel pred proj => proj.gather pred (rel.read db) x

private def descend (q : Path t k) : EnrichmentField s c (.object t) → EnrichmentField s c k
  | .value v => .value (.get q v)

variable (e : MultiEnrichment s c t) (db : Record c)

def apply (x : Record s) : Record t := e.build (fun v => evaluate db x v)

def applyAll (xs : List (Record s)) : List (Record t) := xs.map (e.apply db)

theorem cardinality (xs : List (Record s)) :
    (e.applyAll db xs).length = xs.length := List.length_map _

theorem source_order (xs : List (Record s)) (i : Nat) :
    (e.applyAll db xs)[i]? = xs[i]?.map (e.apply db) := List.getElem?_map

/-- Inspect a destination's binding in the same IR consumed by evaluation. -/
def field (dst : Path t k) := Projection.atPath (fun q v => descend q v) dst e

theorem read_apply (dst : Path t k) (x : Record s) :
    dst.read (e.apply db x) = evaluate db x (e.field dst) := by
  apply Projection.read_build
  intro _ _ q v
  cases v
  rfl

variable {dst : Path t (.collection item)} {rel : Path c (.collection l)}
  {pred : Expr s l flag} {proj : Project s l item}
  (binding : e.field dst = .gather rel pred proj)

include binding

/-- Every collected field equals its standalone correlated lookup. -/
theorem read_gather (x : Record s) :
    dst.read (e.apply db x) = proj.gather pred (rel.read db) x := by
  rw [read_apply, binding]
  rfl

theorem match_cardinality (x : Record s) :
    (dst.read (e.apply db x)).length =
      (rel.read db).countP (fun y => pred.eval x y) := by
  rw [e.read_gather db binding, Project.gather, List.length_map, List.countP_eq_length_filter]
  rfl

theorem match_order (x : Record s) (i : Nat) :
    (dst.read (e.apply db x))[i]? =
      (pred.matchingRows (rel.read db) x)[i]?.map (fun y => proj.eval x y) := by
  rw [e.read_gather db binding, Project.gather, List.getElem?_map]

/-- Any changes outside this binding leave its whole ordered result unchanged. -/
theorem independent (other : Record c) (same : rel.read db = rel.read other) (x : Record s) :
    dst.read (e.apply db x) = dst.read (e.apply other x) := by
  rw [e.read_gather db binding, e.read_gather other binding, same]

/-- Independence also holds across a batch, including repeated sources. -/
theorem batch_independent (other : Record c) (same : rel.read db = rel.read other)
    (xs : List (Record s)) :
    (e.applyAll db xs).map dst.read = (e.applyAll other xs).map dst.read := by
  simp only [applyAll, List.map_map]
  exact congrArg (fun f => xs.map f) (funext (e.independent db binding other same))

/-- Insertions in the selected relation retain all prior occurrences in order,
even if other relations change arbitrarily. -/
theorem sublist (other : Record c) (h : (rel.read db).Sublist (rel.read other)) (x : Record s) :
    (dst.read (e.apply db x)).Sublist (dst.read (e.apply other x)) := by
  rw [e.read_gather db binding, e.read_gather other binding]
  exact proj.gather_sublist pred h x

end MultiEnrichment
end Cohesive
