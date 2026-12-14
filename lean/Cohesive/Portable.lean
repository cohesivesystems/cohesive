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

namespace Cohesive.TransitionSyntax
open Lean Cohesive.Portable
open scoped Cohesive.ExpressionSyntax

/-- Declare an operation with a closed result, optional command schema and
optional event shape. The declaration supplies the diagnostic location.
Guard and body syntax share the ordinary transition elaborator. -/
scoped syntax "transition" term:max str num "{"
  (&"command" term:max)? (&"emits" term:max)? &"returns" term:max
  ("require" cohesiveExpr "else" cohesiveExpr ";"?)* transitionBody "}" : term
macro_rules
  | `(transition $root:term $id:str $rev:num {
        $[command $cmd:term]? $[emits $event:term]? returns $result:term
        $[require $ps:cohesiveExpr else $rs:cohesiveExpr $[;]?]* $body:transitionBody }) => do
    let command := cmd.getD (← `(Shape.nil))
    let event := event.getD (← `(Shape.nil))
    `(({ id := $id, revision := $rev, source := location%,
         command := $command, event := $event, outcome := $result,
         action := transition { $[require $ps else $rs;]* $body } } : Operation $root))

end Cohesive.TransitionSyntax
