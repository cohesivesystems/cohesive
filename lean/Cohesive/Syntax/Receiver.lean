import Cohesive.Portable.Receiver
import Cohesive.Syntax.Flow
import Cohesive.Syntax.Relation

/-! Temporal relations share the ordinary projection and predicate language.
A flow binds the result to a typed command or workflow. -/
namespace Cohesive.Portable
open Lean
open scoped Cohesive.ExpressionSyntax

private def flowKeyword := Parser.nonReservedSymbol "flow" (includeIdent := true)

/-- Address a keyed command with the result of a relational computation. -/
scoped syntax:lead atomic(flowKeyword str num) &"from" term:max &"as" ident
  &"to" ident "(" ident ")" projectionFields &"requires" term:max : term

/-- A workflow receives an entire result row with its exact argument shape. -/
scoped syntax:lead atomic(flowKeyword str num) &"from" term:max
  &"to" ident &"requires" term:max : term

macro_rules
  | `(flow $id:str $rev:num from $src:term as $row:ident to $op:ident ($key:ident)
        $args:projectionFields requires $policy:term) => do
    let path ← ExpressionSyntax.scopedPath row key
    let cmd ← RelationSyntax.boundExpr row none (← `(cohesiveExpr| $args:projectionFields))
    `(Receiver.define $id $rev location% $src (Receiver.Action.call $op (path% $path) $cmd) $policy)
  | `(flow $id:str $rev:num from $src:term to $op:ident requires $policy:term) =>
    `(Receiver.define $id $rev location% $src
      (Receiver.Action.start $op (Project.record (Cohesive.Mapping.identity _))) $policy)

end Cohesive.Portable
