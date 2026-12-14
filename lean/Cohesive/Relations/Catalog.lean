import Cohesive.Portable.IR
import Cohesive.Relations.Mapping

namespace Cohesive

/-- Logical sources in snapshot order. A source is an exact entity declaration.
Two revisions of one ID cannot silently compete for the same snapshot field. -/
structure Catalog where
  /-- Each definition carries its own row schema and key selectors. -/
  entries : List (Σ s : Schema, Entity s)
  /-- One slot per entity ID. Self joins may reuse a slot. -/
  unique : (entries.map fun e => e.2.id).Nodup := by decide

namespace Catalog

private def fields : List (Σ s : Schema, Entity s) → Shape
  | [] => .nil
  | ⟨s, root⟩ :: rest => .field root.id (.collection s.shape) (fields rest)

/-- Pin the snapshot to its catalog even when a different entity revision
would reduce to the same Lean tuple type. -/
structure Snapshot (db : Catalog) where
  /-- One collection per entry in catalog order. Row order and multiplicity are observable. -/
  rows : Record (fields db.entries)

/-- Evidence of an exact definition in the catalog, including its revision and
selectors. A shape-compatible row from an unrelated entity cannot satisfy it. -/
inductive Slot {s : Schema} (root : Entity s) : List (Σ t : Schema, Entity t) → Type where
  /-- The first collection belongs to this definition. -/
  | here : Slot root (⟨s, root⟩ :: rest)
  /-- Skip a different collection. -/
  | next : Slot root rest → Slot root (other :: rest)

/-- Resolve once to a typed collection path. No text lookup occurs during evaluation. -/
def Slot.path {root : Entity s} : Slot root roots → Path (fields roots) (.collection s.shape)
  | .here => .here
  | .next slot => .next slot.path

-- Search only during elaboration. A failed lookup must never fall back to
-- a layout-compatible source or to a different revision of the same ID.
macro "resolveCatalogSlot" : tactic =>
  `(tactic| first
    | (repeat' first | exact .here | refine Slot.next ?_)
      done
    | fail "catalog does not contain the exact entity required by this query")

/-- Evaluate an existing projected read against its catalog slot. This preserves
the point-read assumption of unique scoped keys and its first-match behavior. -/
def read (db : Catalog) {root : Entity s} (q : Portable.IR.PointRead root)
    (snapshot : db.Snapshot) (key : EntityKey root)
    (slot : Slot root db.entries := by resolveCatalogSlot) :
    Option (Record q.result) :=
  q.eval (slot.path.read snapshot.rows) key

/-- A key-filtered left join over two entity sources. The parameter and the
join target are determined by the two references on the driving row. Keep
this outside positive `Query` since a new match can retract an absent result. -/
structure LeftJoin (db : Catalog) {s : Schema} (root : Entity s) where
  /-- Compare this scoped reference with the caller's key before joining. -/
  restrictBy : Reference root
  /-- Resolve each surviving row against the exact referenced entity. -/
  link : Reference root
  /-- Required columns survive even when the lookup misses. -/
  required : Shape
  /-- Columns present as a group for each matching pair. -/
  matched : Shape
  /-- Only the driving row is available here. -/
  project : Mapping s.shape required
  /-- Both rows are available here. -/
  projectMatch : Project s.shape link.targetSchema.shape matched
  /-- Driving collection in the supplied catalog. -/
  left : Slot root db.entries := by resolveCatalogSlot
  /-- Target collection in the same catalog. -/
  right : Slot link.target db.entries := by resolveCatalogSlot

/-- Nested-loop reference semantics. Keep left order, then right order, and
emit one absent result for each unmatched left occurrence. Unlike a point read,
this operation preserves all matching occurrences even in a bag fixture. -/
def LeftJoin.eval {db : Catalog} {root : Entity s} (q : db.LeftJoin root)
    (snapshot : db.Snapshot) (key : EntityKey q.restrictBy.target) :
    List (Record q.required × Option (Record q.matched)) :=
  let right := q.right.path.read snapshot.rows
  (q.left.path.read snapshot.rows).flatMap fun x =>
    if q.restrictBy.key x == key then
      let required := q.project.eval x ()
      let target := q.link.key x
      match right.filter (fun y => q.link.target.key y == target) with
      | [] => [(required, none)]
      | ys => ys.map fun y => (required, some (q.projectMatch.eval x y))
    else []

end Catalog
end Cohesive
