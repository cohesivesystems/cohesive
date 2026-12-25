import Cohesive.Relations.Enrichment
import Cohesive.Model.Navigation
import Cohesive.Relations.Pagination
import Std.Data.HashSet

namespace Cohesive

/-- One scalar selected through a chain of optional to-one relationships.
Each step sees only a matched row of the preceding input. -/
inductive LookupPath (db : Shape) : Shape → Scalar → Type where
  /-- Read the final value. -/
  | field (column : Path row (.scalar k)) : LookupPath db row k
  /-- Skip the remainder if the reference or target is absent. -/
  | step (input : Path db (.collection l)) (key : Path l text)
      (via : TextReference row) (next : LookupPath db l k) : LookupPath db row k

namespace LookupPath
open Enrichment (Failure)

/-- Count occurrences before projecting. A null key never requests a target. -/
def resolve (id : Option String) (matchesFor : String → List α)
    (next : α → Except Failure (Option β)) : Except Failure (Option β) := do
  let some key := id | return none
  if key.isEmpty then throw .invalidKey
  let some hit ← Enrichment.resolve (matchesFor key) some (some ()) (fun _ => none) | return none
  next hit

/-- Follow each present link in the same immutable catalog. -/
def eval (snapshot : Record db) : LookupPath db s k → Record s → Except Failure (Option k.Val)
  | .field column, row => .ok (some (column.read row))
  | .step rel key via rest, row =>
    resolve (via.read row) (fun id => (rel.read snapshot).filter fun y => key.read y == id)
      (rest.eval snapshot)

/-- Only inputs named along the path can affect its value. -/
def same (a b : Record db) : LookupPath db s k → Prop
  | .field _ => True
  | .step rel _ _ rest => rel.read a = rel.read b ∧ rest.same a b

theorem independent (a b : Record db) (path : LookupPath db s k) (h : path.same a b) :
    path.eval a = path.eval b := by
  induction path with
  | field => rfl
  | step rel key via rest ih =>
    rw [same] at h
    funext x
    simp only [eval, h.1, ih h.2]
end LookupPath

/- The same field algebra describes a driver and every selected child.
The parent slot is empty at the top and for a closed named projection.
Lean requires recursive fields whose row index changes to be defined
mutually. The small spine below stores only the typed projection, never
an author callback. -/
mutual
  /-- A field over its source row, the local parent and a shared catalog. -/
  inductive EnrichmentField : Shape → Shape → Shape → Contract → Type where
    /-- Project a local expression. -/
    | value : Expr row parent k → EnrichmentField row parent db k
    /-- Resolve at most one match with an optional fallback. -/
    | single : Path db (.collection l) → Expr row l flag → Expr row l k →
        Option (Expr row .nil k) → EnrichmentField row parent db k
    /-- Project all matching rows in input order. -/
    | gather : Path db (.collection l) → Expr row l flag → Project row l item →
        EnrichmentField row parent db (.collection item)
    /-- Exact identity lookup. Absence supplies null and ambiguity fails. -/
    | optional (path : LookupPath db row k) : EnrichmentField row parent db (.nullable k)
    /-- Correlate before checking key uniqueness and ordering within this owner. -/
    | keyed (rel : Path db (.collection l)) (key : Path l text)
        (pred : Expr row l flag) (sequence : Option (Path l integer)) (project : ChildProjection l row db item) :
        EnrichmentField row parent db (.collection item)

  /-- Recursive storage for a keyed projection with its immediate owner bound. -/
  inductive ChildProjection : Shape → Shape → Shape → Shape → Type where
    /-- Finish the child record. -/
    | nil : ChildProjection row parent db .nil
    /-- Add a named field to the child record. -/
    | cons : EnrichmentField row parent db k → ChildProjection row parent db tail →
        ChildProjection row parent db (.field name k tail)
end

/-- Embed an inline selection with access to the immediate owner. -/
def ChildProjection.ofFields :
    Projection (EnrichmentField l s db) t → ChildProjection l s db t
  | .nil => .nil
  | .cons v tail => .cons v (ofFields tail)

/-- A catalog is an ordinary record with named, collection-valued fields. -/
abbrev MultiEnrichment (source catalog target : Shape) :=
  Projection (EnrichmentField source .nil catalog) target

/-- Attach a closed selection without capturing any outer variables. Only local
expressions mention the empty parent. Nested groups already bind their own owner. -/
def EnrichmentField.bindParent : EnrichmentField l .nil db k → EnrichmentField l s db k
  | .value e => .value (Expr.subst .snapshot (fun p => .left p)
      (fun p => (Project.emptyPath p rfl).elim) e)
  | .single r p e f => .single r p e f
  | .gather r p e => .gather r p e
  | .optional path => .optional path
  | .keyed r k p n fields => .keyed r k p n fields

/-- Embed a standalone selection with the caller's parent scope. -/
def MultiEnrichment.attach : MultiEnrichment l db t → ChildProjection l s db t
  | .nil => .nil
  | .cons v tail => .cons v.bindParent (attach tail)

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

/-- Identity provides a total order alone or as the final tie-breaker. -/
def childOrder (key : Path l text) (sequence : Option (Path l integer)) :
    List (Catalog.PageKey l .nil) :=
  sequence.toList.map Catalog.PageKey.number ++ [.string key]

/-- Validate and order each group before interpreting the selection. A filtered
scan and a prepared bucket use exactly this operation. -/
def keyedRows (key : Path l text) (sequence : Option (Path l integer))
    (project : Record l → Except Failure (Record item))
    (rows : List (Record l)) : Except Failure (List (Record item)) :=
  if validKeys key rows then
    let keys : List (Catalog.PageKey l .nil) := childOrder key sequence
    (Catalog.orderRows keys rows).mapM project
  else .error .invalidKey

mutual
  /-- Interpret a selection in a lexical scope with a typed parent slot. -/
  def selectField (db : Record c) (owner : Record p) (x : Record s) :
      EnrichmentField s p c k → Except Failure (Value k)
    | .value v => .ok (v.eval x owner)
    | .single rel pred v fallback =>
      Enrichment.resolve (pred.matchingRows (rel.read db) x) (fun y => v.eval x y)
        fallback (fun f => f.eval x ())
    | .gather rel pred proj => .ok (proj.gather pred (rel.read db) x)
    | .optional path => path.eval db x
    | .keyed rel key pred seq proj =>
      keyedRows key seq (fun y => projectRow db x y proj) (pred.matchingRows (rel.read db) x)

  /-- The owner visible inside a child is always the current source row. -/
  def projectRow (db : Record c) (x : Record s) (y : Record l) :
      ChildProjection l s c t → Except Failure (Record t)
    | .nil => pure ()
    | .cons v tail => do return (← selectField db x y v, ← projectRow db x y tail)
end

/-- Evaluate a single selection without a parent binding. -/
def evaluate (db : Record c) (x : Record s) (v : EnrichmentField s .nil c k) :=
  selectField db () x v

/-- Conditions for one selection to resolve successfully. -/
def fieldValid (db : Record c) (x : Record s) : EnrichmentField s .nil c k → Prop
  | .single rel pred _ fallback =>
    Enrichment.admissible (pred.matchingRows (rel.read db) x) fallback
  | .optional path => ∃ y, path.eval db x = .ok y
  | .keyed rel key pred seq proj =>
    let rows := pred.matchingRows (rel.read db) x
    let keys : List (Catalog.PageKey _ .nil) := childOrder key seq
    validKeys key rows ∧ ∃ ys, (Catalog.orderRows keys rows).mapM (fun y => projectRow db x y proj) = .ok ys
  | _ => True

theorem evaluate_iff (db : Record c) (x : Record s) (v : EnrichmentField s .nil c k) :
    (∃ y, evaluate db x v = .ok y) ↔ fieldValid db x v := by
  cases v <;> simp [evaluate, selectField, fieldValid, Enrichment.resolve_iff, keyedRows]
  split <;> simp_all

private def descend (q : Path t k) : EnrichmentField s .nil c (.object t) → EnrichmentField s .nil c k
  | .value v => .value (.get q v)
  | .single rel p v f => .single rel p (.get q v) (f.map fun a => .get q a)

private theorem descend_eval (db : Record c) (x : Record s) (q : Path t k)
    (v : EnrichmentField s .nil c (.object t)) :
    evaluate db x (descend q v) = (evaluate db x v).map q.read := by
  cases v with
  | value => rfl
  | single _ _ _ f =>
    simp only [descend, evaluate, selectField, Enrichment.resolve]
    split <;> cases f <;> rfl

/-- Evaluate in DTO declaration order. A failure identifies the output field. -/
def apply : MultiEnrichment s c t → Record c → Record s → Except (String × Failure) (Record t)
  | .nil, _, _ => .ok ()
  | .cons (name := name) v tail, db, x =>
    match evaluate db x v with
    | .error reason => .error (name, reason)
    | .ok y => (apply tail db x).map (y, ·)

/-- Placing a closed selection under any owner preserves both successful
rows and failures. Only the caller's filtering, key scope and order change. -/
theorem attach_eval (e : MultiEnrichment l c t) (db : Record c) (owner : Record s)
    (row : Record l) :
    projectRow db owner row e.attach = (e.apply db row).mapError Prod.snd := by
  induction e with
  | nil => rfl
  | cons v tail ih =>
    have head : selectField db owner row (v.bindParent) = evaluate db row v := by
      cases v with
      | value e =>
        simp only [EnrichmentField.bindParent, selectField, evaluate]
        rw [Expr.subst_eval _ _ _ e row owner row () rfl (fun _ => rfl)
          (fun p => (Project.emptyPath p rfl).elim)]
      | _ => rfl
    rw [attach, projectRow, head, ih, apply]
    cases evaluate db row v <;> cases apply tail db row <;> rfl

/-- Require every field to resolve for this source row. -/
def Valid : MultiEnrichment s c t → Record c → Record s → Prop
  | .nil, _, _ => True
  | .cons v tail, db, x => fieldValid db x v ∧ Valid tail db x

mutual
  /-- Only inputs consulted by the selection need to agree. -/
  def SameInput (a b : Record c) : EnrichmentField s p c k → Prop
    | .value _ => True
    | .single rel _ _ _ => rel.read a = rel.read b
    | .gather rel _ _ => rel.read a = rel.read b
    | .optional path => path.same a b
    | .keyed rel _ _ _ proj => rel.read a = rel.read b ∧ SameLookups a b proj

  /-- Follow all dependencies of nested selections. -/
  def SameLookups (a b : Record c) : ChildProjection l s c result → Prop
    | .nil => True
    | .cons v tail => SameInput a b v ∧ SameLookups a b tail
end

mutual
  private theorem selection_independent (a b : Record c) (owner : Record p) (x : Record s)
      (v : EnrichmentField s p c k) (same : SameInput a b v) :
      selectField a owner x v = selectField b owner x v := by
    cases v <;> simp_all only [SameInput, selectField]
    case optional path => rw [path.independent a b same]
    case keyed proj => simp only [row_independent a b x _ proj same.2]

  private theorem row_independent (a b : Record c) (x : Record s) (y : Record l)
      (p : ChildProjection l s c result) (same : SameLookups a b p) :
      projectRow a x y p = projectRow b x y p := by
    cases p with
    | nil => rfl
    | cons v tail =>
      rw [SameLookups] at same
      rw [projectRow, projectRow, selection_independent a b x y v same.1, row_independent a b x y tail same.2]
end

variable (e : MultiEnrichment s c t) (db : Record c)

theorem success_iff (x : Record s) :
    (∃ y, e.apply db x = .ok y) ↔ e.Valid db x := by
  induction e with
  | nil => simp [apply, Valid]
  | cons v tail ih =>
    rw [Valid, ← evaluate_iff, ← ih]
    simp only [apply]
    cases evaluate db x v <;> cases apply tail db x <;> simp [Except.map]

/-- Project in source order, retaining the failing index on error. -/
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

/-- Find the selection for a typed output path. -/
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

/-- Field-local results are independent of every unrelated input. -/
theorem field_independent (other : Record c) (v : EnrichmentField s .nil c k)
    (same : SameInput db other v) (x : Record s) :
    evaluate db x v = evaluate other x v :=
  selection_independent (p := .nil) db other () x v same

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
  rw [binding, evaluate, selectField] at h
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
