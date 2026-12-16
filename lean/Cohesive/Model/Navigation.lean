import Cohesive.Model.Core

/-!
# Read-only navigation

A Path selects a value that can also be replaced. Navigation composes total
paths with explicit changes of presence or multiplicity. It never fabricates
a write target for an absent record or flattens collections.
-/
namespace Cohesive

/-- Shape of a scalar selection, including each change of cardinality. -/
inductive SelectionType where
  /-- The final scalar, including its exact enum when applicable. -/
  | scalar (kind : Scalar)
  /-- The outer selection may be absent. -/
  | nullable (inner : SelectionType)
  /-- Keep one result per input element in encounter order. -/
  | many (inner : SelectionType)

/-- Lean result type inferred from the entire selector. -/
abbrev SelectionType.Val : SelectionType → Type
  | .scalar k => k.Val
  | .nullable t => Option t.Val
  | .many t => List t.Val

/-- Typed read rooted in one record. All required object traversal uses Path. -/
inductive Navigation : Shape → SelectionType → Type where
  /-- End at a scalar. -/
  | field : Path s (.scalar k) → Navigation s (.scalar k)
  /-- Fail when the selected optional object is absent. -/
  | require : Path s (.optional child) → Navigation child t → Navigation s t
  /-- Skip the remainder on absence, preserving the outer option. -/
  | optional : Path s (.optional child) → Navigation child t → Navigation s (.nullable t)
  /-- Map the continuation over a bag, preserving order and duplicates. -/
  | each : Path s (.collection child) → Navigation child t → Navigation s (.many t)

/-- Read a selector. Failure reports the path to the absent required record.
An absent optional ancestor skips any required descendants. -/
def Navigation.read : Navigation s t → Record s → Except (List String) t.Val
  | .field p, row => .ok (p.read row)
  | .require p next, row =>
    match p.read row with
    | none => .error p.segments
    | some child => (next.read child).mapError (p.segments ++ ·)
  | .optional p next, row =>
    match p.read row with
    | none => .ok none
    | some child => ((next.read child).mapError (p.segments ++ ·)).map some
  | .each p next, row =>
    (p.read row).mapM fun child => (next.read child).mapError (p.segments ++ ·)

/-- An output label paired with the exact selection type inferred from its path. -/
structure ProjectedField (row : Shape) where
  /-- Name in the projected record. -/
  label : String
  /-- Includes each optional or collection step. -/
  {output : SelectionType}
  /-- Select only the requested value. -/
  source : Navigation row output

/-- Ordered read-only selections from one input. Unlike relational Projection,
the results can include nullable scalars and lists of nullable scalars. -/
structure RecordProjection (row : Shape) where
  /-- Public fields in declaration order. Composition preserves that order. -/
  fields : List (ProjectedField row)

namespace RecordProjection

instance : Append (RecordProjection row) where
  append left right := ⟨left.fields ++ right.fields⟩

/-- Check the final set of names after composition and label substitution.
A surrounding record can reserve additional names, such as a collection. -/
def checkLabels (p : RecordProjection row) (reserved : List String := []) : Except String Unit := do
  let mut names := reserved
  for field in p.fields do
    if field.label.isEmpty || names.contains field.label then
      throw s!"invalid or duplicate projection field '{field.label}'"
    names := field.label :: names

/-- Positional carrier, like Record, retaining each selector's cardinality. -/
abbrev Values : List (ProjectedField row) → Type
  | [] => Unit
  | f :: rest => f.output.Val × Values rest

/-- Evaluate the selectors left to right. The first missing required record
reports its source path. Check labels before exposing the tuple by name. -/
def read (p : RecordProjection row) (input : Record row) :
    Except (List String) (Values p.fields) :=
  go p.fields
where
  go : (fields : List (ProjectedField row)) → Except (List String) (Values fields)
    | [] => .ok ()
    | f :: rest => do return (← f.source.read input, ← go rest)

end RecordProjection

/-- A projection of one ordered collection, optionally nested in a record.
The source already contains the collection. This introduces no new query. -/
structure OrderedView (root : Shape) where
  /-- Element shape inferred from the collection selector. -/
  {item : Shape}
  /-- Collection on the root, possibly under required objects. -/
  collection : Path root (.collection item)
  /-- Stable ascending UTF-16 ordinal order. Preserve bag multiplicity. -/
  orderBy : Path item text
  /-- Projection applied to each occurrence. -/
  columns : RecordProjection item
  /-- A named collection alongside root fields, or just the array if absent. -/
  parent : Option (String × RecordProjection root) := none

end Cohesive
