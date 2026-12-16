import Cohesive.Syntax.Entity
import Cohesive.Syntax.Shape
import Cohesive.Syntax.Query
import Cohesive.Syntax.Transition
import Cohesive.Syntax.Workflow
import Cohesive.Portable.ApplicationJson
import Cohesive.Portable.Definitions
import Cohesive.Portable.RuntimeStatus
import Cohesive.Portable.PlacementWire

/-!
# Authoring an application for the portable runtime

Import this module for entity schemas, transition syntax, HTTP bindings and verified export.
Use `Application` for every catalog, including applications with one command.
State and command schemas determine which paths resolve in
guards, assignments and events. Evaluate the transition in Lean with `Cohesive.Transition.decide`,
or call `TransitionModel.fixture` to produce expected decisions for another interpreter.

Use `Application.exportVerified` as the final action of the entry point. The compiler driver expects
one compact model on stdout. Keep traces and examples behind a separate entry mode.
-/

namespace Cohesive.Portable

/-- Declare the root once. Ordinary structure fields retain EntityModule's
dependent types, including ownership of transitions, reads and initializers. -/
scoped syntax "entityModule" ident (&"references" term:max)? term:max : term

open Lean Parser.Term in
macro_rules
  | `(entityModule $root:ident $[references $refs:term]? { $fields:structInstField,* }) => do
    let binding ← match refs with
      | none => `($root)
      | some links => `(Binding.declared $root $links)
    `(({ «schema» := ($root).schema, root := $binding, $fields:structInstField,* } : EntityModule))

/-- Resolve HTTP cases from the expected outcome type and check the complete table. -/
syntax "respond" "{" (ident "=>" num),+ "}" : term
open Lean in
macro_rules
  | `(respond { $[$names:ident => $codes:num],* }) => do
    let keys := names.map fun name => quote (Schema.label name)
    `(ClosedResponses.mk [$[(EnumSchema.member _ $keys, $codes)],*] (by decide))

end Cohesive.Portable

namespace Cohesive.TransitionSyntax
open Lean Lean.Parser.Term
open scoped Cohesive.ExpressionSyntax

private def expression (e : TSyntax `cohesiveExpr) : MacroM Term :=
  ExpressionSyntax.lowerWith (fun id => withRef id do
    let (receiver, path) ← ExpressionSyntax.splitField id "expected an entity or command field"
    `($receiver (path% $path))) e

/-- Give the entity, command, result and optional event on the definition.
The two binders select the original snapshot and the normalized command.
The restricted `do` grammar keeps guards before writes and all exits total. -/
scoped syntax "transition" str num "fun" funBinder funBinder "=>" "do"
  transitionProgram : term
macro_rules
  | `(transition $id:str $rev:num fun $row:funBinder $cmd:funBinder => do
        $program:transitionProgram) => do
    `(Cohesive.Portable.Transition.define $id $rev location% fun $row:funBinder $cmd:funBinder =>
      $(← lower expression program))

/-- Inline contracts abbreviate the same signature with `entity` and `cmd`
as selectors. Omitted command and event shapes are empty. -/
scoped syntax "transition" term:max str num "{" hygieneInfo
  (&"command" term:max)? (&"emits" term:max)? &"returns" term:max
  transitionProgram "}" : term
macro_rules
  | `(transition $root:term $id:str $rev:num { $h:hygieneInfo
        $[command $cmd:term]? $[emits $contracts:term]? returns $result:term
        $program:transitionProgram }) => do
    let command := cmd.getD (← `(Shape.nil))
    let contracts := contracts.getD (← `(Cohesive.Events.named []))
    -- Implicit binders belong to the declaration's scope, even when a
    -- generating macro supplies the entity or schema by antiquotation.
    let row := HygieneInfo.mkIdent h `entity
    let payload := HygieneInfo.mkIdent h `cmd
    `((transition $id $rev fun $row $payload => do
         $program:transitionProgram :
       Cohesive.Portable.Transition $root $command $result $contracts))

end Cohesive.TransitionSyntax
