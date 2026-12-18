import Cohesive.Relations.Enrichment
import Cohesive.Relations.Pagination
import Std.Data.HashSet

namespace Cohesive

/-- A field inside a correlated collection. A lookup selects a scalar from
zero or one row. Missing targets retain their owner, duplicates fail. -/
inductive NestedField (parent row db : Shape) : Contract → Type where
  /-- Ordinary correlated expression, including parent references. -/
  | value : Expr parent row k → NestedField parent row db k
  /-- Exact text identity. Only target absence makes the result null. -/
  | optional (input : Path db (.collection t)) (key : Path t text)
      (via : Path row text) (column : Path t (.scalar k)) : NestedField parent row db (.nullable k)

/-- Named keyed selection, independent of the owner it will be attached to. -/
structure Rooted.Branch (db result : Shape) where
  /-- Input row inferred from the collection. -/
  {row : Shape}
  /-- Logical collection, independent of storage. -/
  input : Path db (.collection row)
  /-- Unique within each owner. -/
  key : Path row text
  /-- No reference to a particular parent may escape into a named selection. -/
  fields : Projection (NestedField .nil row db) result

private def attach : Projection (NestedField .nil l db) t → Projection (NestedField s l db) t
  | .nil => .nil
  | .cons (.value e) tail =>
    let scopedValue := Expr.subst (.lit ()) (fun p => (Project.emptyPath p rfl).elim) (fun p => .right p) e
    .cons (.value scopedValue) (attach tail)
  | .cons (.optional rel key via col) tail => .cons (.optional rel key via col) (attach tail)

/-- Each lookup can observe the source and one relation, never sibling results.
A single lookup is required unless it has a source-only fallback. -/
inductive EnrichmentField (source catalog : Shape) : Contract → Type where
  | value : Expr source .nil k → EnrichmentField source catalog k
  | single : Path catalog (.collection l) → Expr source l flag → Expr source l k →
      Option (Expr source .nil k) → EnrichmentField source catalog k
  | gather : Path catalog (.collection l) → Expr source l flag → Project source l item →
      EnrichmentField source catalog (.collection item)
  /-- One keyed collection per source row. Identity breaks sequence ties.
  Unkeyed gather continues to preserve input order and multiplicity. -/
  | keyed (rel : Path catalog (.collection l)) (key : Path l text)
      (pred : Expr source l flag) (sequence : Path l integer) (project : Projection (NestedField source l catalog) item) :
      EnrichmentField source catalog (.collection item)

/-- Attach a reusable selection to a correlated predicate and order. -/
def Rooted.Branch.collectRows (b : Rooted.Branch db item) (pred : Expr s b.row flag)
    (sequence : Path b.row integer) : EnrichmentField s db (.collection item) :=
  .keyed b.input b.key pred sequence (attach b.fields)

/-- A catalog is an ordinary record with named, collection-valued fields. -/
abbrev MultiEnrichment (source catalog target : Shape) :=
  Projection (EnrichmentField source catalog) target

namespace MultiEnrichment
open Enrichment (Failure)

/-- Check the identity contract of one keyed group, including the root group. -/
def validKeys (key : Path l text) (rows : List (Record l)) : Bool := Id.run do
  let mut seen : Std.HashSet String := {}
  for row in rows do
    let id := key.read row
    if id.isEmpty || seen.contains id then return false
    seen := seen.insert id
  return true

private def projectRow (db : Record c) (x : Record s) (y : Record l) :
    Projection (NestedField s l c) t → Except Failure (Record t)
  | .nil => pure ()
  | .cons (.value v) tail => do return (v.eval x y, ← projectRow db x y tail)
  | .cons (.optional rel key via col) tail => do
    let id := via.read y
    if id.isEmpty then throw .invalidKey
    let matches' := (rel.read db).filter fun z => key.read z == id
    let value ← Enrichment.resolve matches' (fun z => some (col.read z)) (some ()) (fun _ => none)
    return (value, ← projectRow db x y tail)

/-- Assemble one complete correlated group. The same operation consumes
a filtered scan or a prepared hash bucket. Never truncate an owner. -/
def keyedRows (db : Record c) (key : Path l text) (sequence : Path l integer)
    (project : Projection (NestedField s l c) item)
    (x : Record s) (rows : List (Record l)) : Except Failure (List (Record item)) :=
  if validKeys key rows then
    let keys : List (Catalog.PageKey l .nil) := [.number sequence, .string key]
    (Catalog.orderRows keys rows).mapM fun y => projectRow db x y project
  else .error .invalidKey

def evaluate (db : Record c) (x : Record s) :
    EnrichmentField s c k → Except Failure (Value k)
  | .value v => .ok (v.eval x ())
  | .single rel pred v fallback =>
    Enrichment.resolve (pred.matchingRows (rel.read db) x) (fun y => v.eval x y)
      fallback (fun f => f.eval x ())
  | .gather rel pred proj => .ok (proj.gather pred (rel.read db) x)
  | .keyed rel key pred seq proj => keyedRows db key seq proj x (pred.matchingRows (rel.read db) x)

def fieldValid (db : Record c) (x : Record s) : EnrichmentField s c k → Prop
  | .single rel pred _ fallback =>
    Enrichment.admissible (pred.matchingRows (rel.read db) x) fallback
  | .keyed rel key pred seq proj =>
    let rows := pred.matchingRows (rel.read db) x
    let keys : List (Catalog.PageKey _ .nil) := [.number seq, .string key]
    validKeys key rows ∧ ∃ ys, (Catalog.orderRows keys rows).mapM (fun y => projectRow db x y proj) = .ok ys
  | _ => True

theorem evaluate_iff (db : Record c) (x : Record s) (v : EnrichmentField s c k) :
    (∃ y, evaluate db x v = .ok y) ↔ fieldValid db x v := by
  cases v <;> simp [evaluate, fieldValid, Enrichment.resolve_iff, keyedRows]
  split <;> simp_all

private def descend (q : Path t k) : EnrichmentField s c (.object t) → EnrichmentField s c k
  | .value v => .value (.get q v)
  | .single rel p v f => .single rel p (.get q v) (f.map fun a => .get q a)

private theorem descend_eval (db : Record c) (x : Record s) (q : Path t k)
    (v : EnrichmentField s c (.object t)) :
    evaluate db x (descend q v) = (evaluate db x v).map q.read := by
  cases v with
  | value => rfl
  | single _ _ _ f =>
    simp only [descend, evaluate, Enrichment.resolve]
    split <;> cases f <;> rfl

/-- Evaluate in DTO declaration order. A failure identifies the output field. -/
def apply : MultiEnrichment s c t → Record c → Record s → Except (String × Failure) (Record t)
  | .nil, _, _ => .ok ()
  | .cons (name := name) v tail, db, x =>
    match evaluate db x v with
    | .error reason => .error (name, reason)
    | .ok y => (apply tail db x).map (y, ·)

def Valid : MultiEnrichment s c t → Record c → Record s → Prop
  | .nil, _, _ => True
  | .cons v tail, db, x => fieldValid db x v ∧ Valid tail db x

variable (e : MultiEnrichment s c t) (db : Record c)

theorem success_iff (x : Record s) :
    (∃ y, e.apply db x = .ok y) ↔ e.Valid db x := by
  induction e with
  | nil => simp [apply, Valid]
  | cons v tail ih =>
    rw [Valid, ← evaluate_iff, ← ih]
    simp only [apply]
    cases evaluate db x v <;> cases apply tail db x <;> simp [Except.map]

def applyAll (xs : List (Record s)) := Enrichment.batch (e.apply db) xs 0

theorem total_iff (xs : List (Record s)) :
    (∃ ys, e.applyAll db xs = .ok ys) ↔ ∀ x ∈ xs, e.Valid db x := by
  simp only [applyAll, Enrichment.batch_iff, success_iff]

theorem cardinality {xs : List (Record s)} {ys : List (Record t)}
    (ok : e.applyAll db xs = .ok ys) : ys.length = xs.length :=
  (Enrichment.batch_order ok).1

theorem source_order {xs : List (Record s)} {ys : List (Record t)}
    (ok : e.applyAll db xs = .ok ys) (i : Nat) :
    ys[i]?.map Except.ok = xs[i]?.map (e.apply db) :=
  (Enrichment.batch_order ok).2 i

def field (dst : Path t k) := Projection.atPath (fun q v => descend q v) dst e

theorem read_apply (dst : Path t k) {x : Record s} {y : Record t}
    (ok : e.apply db x = .ok y) : evaluate db x (e.field dst) = .ok (dst.read y) := by
  induction dst with
  | here =>
    cases e with
    | cons v tail =>
      rw [apply] at ok
      split at ok
      · contradiction
      next a ha =>
        cases h : apply tail db x <;> rw [h] at ok <;> cases ok
        exact ha
  | next q ih =>
    cases e with
    | cons v tail =>
      rw [apply] at ok
      split at ok
      · contradiction
      · cases h : apply tail db x <;> rw [h] at ok <;> cases ok
        exact ih tail h
  | down p q ih _ =>
    rw [field, Projection.atPath, descend_eval]
    change (evaluate db x (e.field p)).map q.read = _
    rw [ih e ok]
    rfl

/-- Only the collections actually consulted by the projection need to agree. -/
def SameLookups (a b : Record c) : {t : Shape} → Projection (NestedField s l c) t → Prop
  | _, .nil => True
  | _, .cons (.value _) tail => SameLookups a b tail
  | _, .cons (.optional input ..) tail => input.read a = input.read b ∧ SameLookups a b tail

private theorem row_independent (a b : Record c) (x : Record s) (y : Record l)
    (p : Projection (NestedField s l c) t) (same : SameLookups a b p) :
    projectRow a x y p = projectRow b x y p := by
  induction p with
  | nil => rfl
  | cons v tail ih =>
    cases v with
    | value =>
      rw [SameLookups] at same
      simp only [projectRow, ih same]
    | optional =>
      rw [SameLookups] at same
      simp only [projectRow, same.1, ih same.2]

/-- The snapshot dependencies of a field, including each nested selection. -/
def SameInput (a b : Record c) : EnrichmentField s c k → Prop
  | .value _ => True
  | .single rel _ _ _ => rel.read a = rel.read b
  | .gather rel _ _ => rel.read a = rel.read b
  | .keyed rel _ _ _ proj => rel.read a = rel.read b ∧
    SameLookups a b proj

/-- Field-local results, including missing and ambiguous errors, are independent
of every other relation even when the entire DTO cannot be built. -/
theorem field_independent (other : Record c) (v : EnrichmentField s c k)
    (same : SameInput db other v) (x : Record s) :
    evaluate db x v = evaluate other x v := by
  cases v <;> simp_all only [SameInput, evaluate]
  simp only [keyedRows, row_independent db other x _ _ same.2]

theorem independent (other : Record c) (dst : Path t k)
    (same : SameInput db other (e.field dst)) {x : Record s} {a b : Record t}
    (ha : e.apply db x = .ok a) (hb : e.apply other x = .ok b) :
    dst.read a = dst.read b := by
  have h := field_independent db other _ same x
  rw [e.read_apply db dst ha, e.read_apply other dst hb] at h
  exact Except.ok.inj h

theorem batch_independent (other : Record c) (dst : Path t k)
    (same : SameInput db other (e.field dst)) {xs : List (Record s)} {a b : List (Record t)}
    (ha : e.applyAll db xs = .ok a) (hb : e.applyAll other xs = .ok b) :
    a.map dst.read = b.map dst.read := by
  apply List.ext_getElem?
  intro i
  have h := e.source_order db ha i
  have g := e.source_order other hb i
  rw [List.getElem?_map, List.getElem?_map]
  cases hx : xs[i]? <;> cases ha₁ : a[i]? <;> cases hb₁ : b[i]? <;> simp_all only
    [Option.map_none, Option.map_some, reduceCtorEq, Option.some.injEq]
  exact e.independent db other dst same h.symm g.symm

theorem single_cardinality {dst : Path t k} {rel : Path c (.collection l)}
    {pred : Expr s l flag} {v : Expr s l k} {fallback : Option (Expr s .nil k)}
    (binding : e.field dst = .single rel pred v fallback)
    {x : Record s} {y : Record t} (ok : e.apply db x = .ok y) :
    Enrichment.admissible (pred.matchingRows (rel.read db) x) fallback := by
  have h := (evaluate_iff db x (e.field dst)).mp ⟨_, e.read_apply db dst ok⟩
  rw [binding] at h
  exact h

variable {dst : Path t (.collection item)} {rel : Path c (.collection l)}
  {pred : Expr s l flag} {proj : Project s l item}
  (binding : e.field dst = .gather rel pred proj)
  {x : Record s} {y : Record t} (ok : e.apply db x = .ok y)

include binding ok

theorem read_gather : dst.read y = proj.gather pred (rel.read db) x := by
  have h := e.read_apply db dst ok
  rw [binding, evaluate] at h
  exact (Except.ok.inj h).symm

theorem match_cardinality :
    (dst.read y).length = (rel.read db).countP (fun z => pred.eval x z) := by
  rw [e.read_gather db binding ok, Project.gather, List.length_map, List.countP_eq_length_filter]
  rfl

theorem match_order (i : Nat) :
    (dst.read y)[i]? =
      (pred.matchingRows (rel.read db) x)[i]?.map (fun z => proj.eval x z) := by
  rw [e.read_gather db binding ok, Project.gather, List.getElem?_map]

theorem sublist (other : Record c) (h : (rel.read db).Sublist (rel.read other))
    {z : Record t} (hz : e.apply other x = .ok z) :
    (dst.read y).Sublist (dst.read z) := by
  rw [e.read_gather db binding ok, e.read_gather other binding hz]
  exact proj.gather_sublist pred h x

end MultiEnrichment
end Cohesive
