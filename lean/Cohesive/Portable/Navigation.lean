import Lean
import Cohesive.Model.Navigation

namespace Cohesive.Portable.IR

/-- The operation after selecting a record container. Required record
steps stay inside a total path. No spelling of a label is reserved. -/
inductive Traversal where
  /-- Absence fails this read. -/
  | require
  /-- Absence produces null without evaluating the suffix. -/
  | optional
  /-- Map the suffix over the selected collection in encounter order. -/
  | each
  deriving BEq, Lean.ToJson

/-- A resolved read. Every path is a nonempty sequence of field labels,
never a dot-separated string. A reader checks each against its own scope. -/
structure Selector where
  /-- Traversals from outermost to innermost. -/
  steps : List (Traversal × List String)
  /-- Total path to a scalar in the final scope. -/
  leaf : List String
  deriving BEq, Lean.ToJson

private def Selector.prepend (op : Traversal) (p : Path s k) (tail : Selector) : Selector :=
  { tail with steps := (op, p.segments) :: tail.steps }

/-- Erase shape indices only after the authoring path has been resolved. -/
def Selector.lower : Navigation s t → Selector
  | .field p => ⟨[], p.segments⟩
  | .require p next => (lower next).prepend .require p
  | .optional p next => (lower next).prepend .optional p
  | .each p next => (lower next).prepend .each p

end Cohesive.Portable.IR
