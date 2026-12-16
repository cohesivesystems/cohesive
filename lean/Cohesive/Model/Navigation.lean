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

end Cohesive
