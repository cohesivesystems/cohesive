import Cohesive.Portable.EventScope
import Cohesive.Syntax.Entity
import Cohesive.Syntax.Shape
import Cohesive.Syntax.Query
import Cohesive.Syntax.View
import Cohesive.Syntax.Transition
import Cohesive.Syntax.Workflow
import Cohesive.Portable.ApplicationJson
import Cohesive.Syntax.RelationalFlow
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

open scoped Cohesive.ExpressionSyntax
open Lean.Parser.Term in
/-- Inline references are selectors on the declared root. The invariant has
only an entity binding. Remaining fields use the ordinary module types. -/
scoped syntax "entityModule" ident "{" &"references" "{" (ident "→" ident ","?)+ "}"
  &"invariant" ":=" cohesiveExpr ","? (withPosition(structInstField) ","?)+ "}" : term

open Lean Lean.Parser.Term in
macro_rules
  | `(entityModule $root:ident {
        references { $[$keys:ident → $targets:ident $[,]?]* }
        invariant := $inv:cohesiveExpr $[,]?
        $[$fields:structInstField $[,]?]* }) => do
    Schema.checkFieldNames keys "reference"
    let refs ← (keys.zip targets).mapM fun (key, target) => withRef key do
      `(Entity.references $root (path% $key) $target)
    let test ← ExpressionSyntax.lower "entity" none inv
    `(entityModule $root references [$refs,*] {
        invariant := $test, $fields:structInstField,* })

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

-- Like workflow requests, keep the keyword contextual so that a command
-- parameter may itself be called request.
private def requestKeyword := Parser.nonReservedSymbol "request" (includeIdent := true)

/-- Declare a request with two required terminal contracts. -/
scoped syntax:lead atomic(requestKeyword str num) "{" &"input" ":=" term ","
  &"output" ":=" term "," &"errors" ":=" term "}" : term
macro_rules
  | `(request $id:str $rev:num { input := $i:term, output := $o:term, errors := $f:term }) =>
    `(({ id := $id, revision := $rev, input := $i, output := $o, errors := $f } :
        Cohesive.Portable.RequestContract))

/-- Dispatch after the initiating commit. Both handlers are mandatory.
Their projections use the original command plus `reply` or `error`. -/
scoped syntax requestKeyword ident projectionFields &"reply" &"to" ident projectionFields
  &"on" &"failure" ident projectionFields ";"? "return" cohesiveExpr : transitionBody

/-- Suspend after the guards. Only the continuation may write or publish. -/
scoped syntax "let" ident "←" &"request" ident projectionFields "else" "." ident
  ";"? transitionProgram : transitionBody

-- Split at a single unconditional request. Keep all other constructs in
-- the original transition grammar so their guard and write semantics agree.
private partial def splitRequest (b : TSyntax `transitionBody) :
    MacroM (Option (TSyntax `transitionBody × TSyntax `transitionBody)) := do
  match b with
  | `(transitionBody| request $_:ident $_:projectionFields reply to $_:ident $_:projectionFields
        on failure $_:ident $_:projectionFields $[;]? return $v:cohesiveExpr) =>
    return some (← `(transitionBody| return $v:cohesiveExpr), b)
  | `(transitionBody| set $_:ident := $_:cohesiveExpr $[;]? $rest:transitionBody)
  | `(transitionBody| publish $_:cohesiveExpr $[;]? $rest:transitionBody)
  | `(transitionBody| publish $_:ident $_:projectionFields $[;]? $rest:transitionBody)
  | `(transitionBody| emit $_:cohesiveExpr $[;]? $rest:transitionBody)
  | `(transitionBody| emit $_:ident $_:projectionFields $[;]? $rest:transitionBody) =>
    let some (suffix, site) ← splitRequest rest | return none
    return some (⟨b.raw.setArg (b.raw.getNumArgs - 1) suffix.raw⟩, site)
  | _ => return none

private def arguments (fields : TSyntax `projectionFields) : MacroM Term := do
  expression (← `(cohesiveExpr| $fields:projectionFields))

/-- Give the entity, command, result and optional event on the definition.
The two binders select the original snapshot and the normalized command.
The restricted `do` grammar keeps guards before writes and all exits total. -/
scoped syntax "transition" str num "fun" funBinder funBinder "=>" "do"
  transitionProgram : term
macro_rules
  | `(transition $id:str $rev:num fun $row:funBinder $cmd:funBinder => do
        $program:transitionProgram) => do
    let `(transitionProgram| $[require $_:cohesiveExpr else $_:cohesiveExpr $[;]?]* $b:transitionBody) := program
      | Macro.throwUnsupported
    let replaceBody := fun (next : TSyntax `transitionBody) =>
      (⟨program.raw.setArg (program.raw.getNumArgs - 1) next.raw⟩ : TSyntax `transitionProgram)
    if let `(transitionBody| let $answer:ident ← request $spec:ident $args:projectionFields
        else .$reason:ident $[;]? $rest:transitionProgram) := b then
      let entry := replaceBody (← `(transitionBody| return .$reason:ident))
      return ← `(Cohesive.Portable.Interaction.suspend $spec $id $rev location%
        (fun $row:funBinder $cmd:funBinder => ($(← lower expression entry), $(← arguments args)))
        (fun $row:funBinder $cmd:funBinder $answer => $(← lower expression rest))
        (EnumSchema.member _ $(quote (Schema.label reason))))
    if let some (first, site) ← splitRequest b then
      let `(transitionBody| request $spec:ident $args:projectionFields
          reply to $ok:ident $success:projectionFields
          on failure $bad:ident $failure:projectionFields $[;]? return $_:cohesiveExpr) := site
        | Macro.throwUnsupported
      let reply := mkIdentFrom site `reply
      let error := mkIdentFrom site `error
      return ← `(Cohesive.Portable.Interaction.deferred $spec
        (Cohesive.Portable.Transition.define $id $rev location% fun $row:funBinder $cmd:funBinder =>
          $(← lower expression (replaceBody first)))
        (fun $row:funBinder $cmd:funBinder => $(← arguments args))
        (Cohesive.Portable.ResponseRoute.bind $ok fun $cmd:funBinder $reply => $(← arguments success))
        (Cohesive.Portable.ResponseRoute.bind $bad fun $cmd:funBinder $error => $(← arguments failure)))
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
