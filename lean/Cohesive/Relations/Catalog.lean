import Cohesive.Portable.IR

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

/-- The ordered record layout used at the query snapshot boundary. -/
abbrev snapshotShape (db : Catalog) := fields db.entries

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

end Catalog
end Cohesive
