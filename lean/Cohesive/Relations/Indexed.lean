import Cohesive.Relations.MultiEnrichment

namespace Cohesive

/-- Physical access choices in lookup declaration order. -/
inductive Access where
  /-- Evaluate the predicate on every input row. -/
  | scan
  /-- Read the bucket for an exact key of this scalar kind. -/
  | hash (kind : Scalar)
  deriving Repr, DecidableEq

/-- A snapshot-specific executable interpretation. The equality proof is
erased at runtime. Only the original enrichment IR is portable. -/
structure Prepared {α β : Type} (reference : α → β) where
  /-- Physical choices in declaration order. -/
  access : List Access
  /-- Evaluate against the prepared snapshot. -/
  run : α → β
  /-- Agreement for every referring row, including failures. -/
  correct : ∀ x, run x = reference x

namespace Indexed
open Std

-- Prepend while folding from the right to retain every occurrence in input order.
private def buckets {κ α : Type} [BEq κ] [Hashable κ] (key : α → κ)
    (rows : List α) : HashMap κ (List α) :=
  rows.foldr (fun y m => m.insert (key y) (y :: m[key y]?.getD [])) ∅

private theorem bucket_exact {κ α : Type} [BEq κ] [Hashable κ] [LawfulBEq κ]
    (key : α → κ) (rows : List α) (k : κ) :
    (buckets key rows)[k]?.getD [] = rows.filter (fun y => key y == k) := by
  induction rows with
  | nil => simp [buckets]
  | cons y ys ih =>
    unfold buckets at *
    rw [List.foldr_cons, HashMap.getElem?_insert, List.filter_cons]
    split
    next h => rw [beq_iff_eq.mp h]; simp [ih]
    · exact ih

private def hashProbe {κ : Type} [BEq κ] [Hashable κ] [LawfulBEq κ]
    (kind : Scalar) (pred : Expr s l flag) (rows : List (Record l))
    (src : Record s → κ) (key : Record l → κ)
    (law : ∀ x y, pred.eval x y = (key y == src x)) :
    Prepared (pred.matchingRows rows) :=
  let index := buckets key rows
  ⟨[.hash kind], fun x => index[src x]?.getD [], by
    intro x
    rw [bucket_exact]
    simp only [Expr.matchingRows, law]⟩

/-- Index typed scalar equality in either orientation. All other predicates
retain exact scan semantics, including computed and compound predicates. -/
def probe (rows : List (Record l)) :
    (p : Expr s l flag) → Prepared (p.matchingRows rows)
  | .eq (k := k) (.left src) (.right key) => by
    let kind := k
    cases k <;> exact hashProbe kind _ rows src.read key.read (by
      intro x y
      apply Bool.eq_iff_iff.mpr
      simp only [Expr.eval, Scalar.equal, beq_iff_eq]
      exact eq_comm)
  | .eq (k := k) (.right key) (.left src) => by
    let kind := k
    cases k <;> exact hashProbe kind _ rows src.read key.read (by intros; rfl)
  | p => ⟨[.scan], p.matchingRows rows, fun _ => rfl⟩

end Indexed

/-- Reuse the matched bucket but evaluate the projection with the current
source row. Sharing projected DTOs by key would lose other source fields. -/
private def Prepared.mapWith {ref : α → β} (p : Prepared ref) (f : α → β → γ) :
    Prepared (fun x => f x (ref x)) :=
  ⟨p.access, fun x => f x (p.run x), fun x => congrArg (f x) (p.correct x)⟩

/-- Prepare one optional or required scalar selection. -/
def Enrichment.prepare (e : Enrichment s l t) (rows : List (Record l)) :
    Prepared (e.apply rows) :=
  (Indexed.probe rows e.predicate).mapWith fun x ys =>
    resolve ys (fun y => e.project.eval x y) e.fallback (fun m => m.apply x)

/-- Prepare an ordered bag of matches per source row. -/
def CollectionEnrichment.prepare (e : CollectionEnrichment s l t) (rows : List (Record l)) :
    Prepared (e.apply rows) := by
  let assemble (x : Record s) (ys : List (Record l)) :=
    e.assemble.eval x (ys.map (fun y => e.project.eval x y), ())
  exact (Indexed.probe rows e.predicate).mapWith assemble

namespace Parallel

-- Keep the wait behind a call boundary so the caller computes the right
-- branch while the spawned left branch is runnable.
@[noinline] private def finish (task : Task α) (right : β) := (task.get, right)

/-- Pure fork/join. The result positions are independent of completion order. -/
@[noinline] def pair (left : Unit → α) (right : Unit → β) : α × β :=
  finish (Task.spawn left) (right ())

theorem pair_eq (left : Unit → α) (right : Unit → β) :
    pair left right = (left (), right ()) := rfl

/-- Preserve short-circuiting when the right branch is sequential. -/
def ordered (fork : Bool) (left : Unit → α) (right : Unit → β)
    (join : α → (Unit → β) → γ) : γ :=
  if fork then
    let (a, b) := pair left right
    join a (fun _ => b)
  else join (left ()) right

theorem ordered_eq (fork : Bool) (left : Unit → α) (right : Unit → β)
    (join : α → (Unit → β) → γ) :
    ordered fork left right join = join (left ()) right := by
  cases fork <;> rfl

end Parallel

namespace MultiEnrichment

-- Index each input once. A missing intermediate stops evaluation before the next probe.
private def preparePath (db : Record c) :
    (p : LookupPath c s k) → Prepared (p.eval db)
  | .field col => ⟨[], fun x => .ok (some (col.read x)), fun _ => rfl⟩
  | .step rel key via rest =>
    let rows := rel.read db
    let index := Indexed.buckets key.read rows
    let tail := preparePath db rest
    ⟨.hash .text :: tail.access, fun x =>
      LookupPath.resolve (via.read x) (fun id => index[id]?.getD []) tail.run, by
      intro x
      have exactRows : (fun id => index[id]?.getD []) =
          (fun id => rows.filter fun y => key.read y == id) := funext (Indexed.bucket_exact key.read rows)
      have exactTail : tail.run = rest.eval db := funext tail.correct
      rw [exactRows, exactTail]
      rfl⟩

private def prepareField (db : Record c) :
    (v : EnrichmentField s .nil c k) → Prepared (fun x => evaluate db x v)
  | .value v => ⟨[], fun x => .ok (v.eval x ()), fun _ => rfl⟩
  | .single (l := l) rel pred v fallback => by
    let resolve (x : Record s) (ys : List (Record l)) :=
      Enrichment.resolve ys (fun y => v.eval x y) fallback (fun f => f.eval x ())
    exact (Indexed.probe (rel.read db) pred).mapWith resolve
  | .gather (item := item) rel pred proj =>
    (Indexed.probe (rel.read db) pred).mapWith (γ := Except Enrichment.Failure (List (Record item))) fun x ys =>
      .ok (ys.map fun y => proj.eval x y)
  | .optional path => preparePath db path
  | .keyed rel key pred seq proj =>
    (Indexed.probe (rel.read db) pred).mapWith fun x =>
      keyedRows key seq (fun y => projectRow db x y proj)

private def prepareWith : Nat → (e : MultiEnrichment s c t) → (db : Record c) → Prepared (e.apply db)
  | _, .nil, _ => ⟨[], fun _ => .ok (), fun _ => rfl⟩
  | forks, .cons (name := name) head tail, db =>
    let first := prepareField db head
    let rest := prepareWith (if first.access.isEmpty then forks else forks - 1) tail db
    let fork := forks > 0 && !first.access.isEmpty && !rest.access.isEmpty
    ⟨first.access ++ rest.access, fun x =>
      Parallel.ordered fork (fun _ => first.run x) (fun _ => rest.run x) fun result next =>
        match result with
        | .error reason => .error (name, reason)
        | .ok y => (next ()).map (y, ·), by
        intro x
        simp only [Parallel.ordered_eq, first.correct, rest.correct]
        rfl⟩

/-- Build each field's access path once for the supplied immutable catalog. -/
def prepare (e : MultiEnrichment s c t) (db : Record c) := prepareWith 0 e db

/-- At most lanes - 1 speculative lookup tasks per row. Source-only fields
stay inline. The first failed field in declaration order wins. -/
def prepareParallel (e : MultiEnrichment s c t) (db : Record c)
    (lanes : Nat) (_positive : 0 < lanes := by decide) :=
  prepareWith (lanes - 1) e db

end MultiEnrichment
end Cohesive
