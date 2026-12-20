import Cohesive.Portable.Receiver
import Cohesive.Syntax.Flow

/-! Event receivers share the workflow call syntax and typed projection
language. Only the event binder is visible in keys and mapped expressions. -/
namespace Cohesive.Portable
open Lean
open scoped Cohesive.ExpressionSyntax

private def receiverKeyword := Parser.nonReservedSymbol "receiver" (includeIdent := true)

private def callKeyword := Parser.nonReservedSymbol "call" (includeIdent := true)
private def startKeyword := Parser.nonReservedSymbol "start" (includeIdent := true)

/-- One named receiver projects a command or a workflow invocation. -/
declare_syntax_cat receiverAction
/-- Select a text key from the publication. -/
scoped syntax callKeyword ident "(" ident ")" projectionFields : receiverAction
/-- Build a complete workflow request. -/
scoped syntax startKeyword ident projectionFields : receiverAction

/-- Name one consumer of an exact producer's publication. -/
scoped syntax:lead atomic(receiverKeyword str num) &"on" ident &"from" ident &"as" ident
  receiverAction &"requires" term:max : term

private def arguments (binder : Ident) (fields : TSyntax `projectionFields) : MacroM Term := do
  ExpressionSyntax.lowerWith (fun id => do
    let path ← ExpressionSyntax.scopedPath binder id
    `(Cohesive.Expr.left (path% $path))) (← `(cohesiveExpr| $fields:projectionFields))

macro_rules
  | `(receiver $id:str $rev:num on $event:ident from $producer:ident as $binder:ident
        $action:receiverAction requires $policy:term) => do
    let target ← match action with
      | `(receiverAction| call $op:ident ($key:ident) $args:projectionFields) => do
        let path ← ExpressionSyntax.scopedPath binder key
        `(Receiver.Action.call $op (path% $path) $(← arguments binder args))
      | `(receiverAction| start $op:ident $args:projectionFields) => do
        `(Receiver.Action.start $op $(← arguments binder args))
      | _ => Macro.throwUnsupported
    `(Receiver.define $id $rev location% $producer $event $target $policy)

end Cohesive.Portable
