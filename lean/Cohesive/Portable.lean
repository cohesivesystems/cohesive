import Cohesive.Syntax.Entity
import Cohesive.Syntax.Shape
import Cohesive.Syntax.Query
import Cohesive.Syntax.Transition
import Cohesive.Portable.Link

/-!
# Authoring an application for the portable runtime

Import this module for entity schemas, transition syntax, HTTP bindings and verified export.
Use `Application` for a linked catalog or `SingleOperation` for one standalone transition.
State and command schemas determine which paths resolve in
guards, assignments and events. Evaluate the transition in Lean with `Transition.decide`,
or call `fixture` to produce expected decisions for another interpreter.

Use `Application.exportVerified` or the standalone `exportVerified` as the final action of the entry point. The compiler driver expects
one compact model on stdout. Keep traces and examples behind a separate entry mode.
-/

namespace Cohesive.Portable

/-- Resolve HTTP cases from the expected outcome type and check the complete table. -/
syntax "respond" "{" (ident "=>" num),+ "}" : term
open Lean in
macro_rules
  | `(respond { $[$names:ident => $codes:num],* }) => do
    let keys := names.map fun name => quote name.getId.toString
    `(ClosedResponses.mk [$[(EnumSchema.member _ $keys, $codes)],*] (by decide))

open Lean in
/-- Capture the source filename, line and column without embedding the checkout root. -/
elab "location%" : term => do
  let pos := (← getFileMap).toPosition (← getRef).getPos?.get!
  let file := System.FilePath.mk (← getFileName)
  return mkStrLit s!"{file.fileName.get!}:{pos.line}:{pos.column + 1}"

end Cohesive.Portable
