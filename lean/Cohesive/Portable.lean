import Cohesive.Syntax.Entity
import Cohesive.Syntax.Shape
import Cohesive.Syntax.Transition
import Cohesive.Portable.Export

namespace Cohesive.Portable

/-- Resolve HTTP cases from the expected outcome type and check the complete table. -/
syntax "respond" "{" (ident "=>" num),+ "}" : term
open Lean in
macro_rules
  | `(respond { $[$names:ident => $codes:num],* }) => do
    let keys := names.map fun name => quote name.getId.toString
    `(ClosedResponses.mk [$[(EnumSchema.member _ $keys, $codes)],*] (by decide))

-- Capture a portable declaration location, excluding the checkout root.
open Lean in
elab "location%" : term => do
  let pos := (← getFileMap).toPosition (← getRef).getPos?.get!
  let file := System.FilePath.mk (← getFileName)
  return mkStrLit s!"{file.fileName.get!}:{pos.line}:{pos.column + 1}"

end Cohesive.Portable
