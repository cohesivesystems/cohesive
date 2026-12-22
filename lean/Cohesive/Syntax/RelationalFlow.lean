import Cohesive.Portable.RelationalFlow
import Cohesive.Syntax.Flow
import Cohesive.Syntax.Relation

/-! Temporal relations share the ordinary projection and predicate language.
A flow binds the result to a typed command or workflow. -/
namespace Cohesive.Portable
open Lean
open scoped Cohesive.ExpressionSyntax

/-- Read the previous checkpoint and the current occurrence in a simultaneous update. -/
scoped macro "step% " e:cohesiveExpr : term =>
  ExpressionSyntax.lower "state" (some "input") e

private def flowKeyword := Parser.nonReservedSymbol "flow" (includeIdent := true)

/-- Address a keyed command with the result of a relational computation. -/
scoped syntax:lead atomic(flowKeyword str num) &"from" term:max (&"through" term:max)? &"as" ident
  &"to" ident "(" ident ")" projectionFields &"requires" term:max : term

/-- A workflow receives an entire result row with its exact argument shape. -/
scoped syntax:lead atomic(flowKeyword str num) &"from" term:max (&"through" term:max)?
  &"to" ident &"requires" term:max : term

private def transformSource (src : Term) (stage : Option Term) : MacroM Term :=
  match stage with
  | some f => `(($src).through $f)
  | none => pure src

macro_rules
  | `(flow $id:str $rev:num from $src:term $[through $stage:term]? as $row:ident to $op:ident ($key:ident)
        $args:projectionFields requires $policy:term) => do
    let path ← ExpressionSyntax.scopedPath row key
    let cmd ← RelationSyntax.boundExpr row none (← `(cohesiveExpr| $args:projectionFields))
    `(RelationalFlow.define $id $rev location% $(← transformSource src stage)
      (RelationalFlow.Action.call $op (path% $path) $cmd) $policy)
  | `(flow $id:str $rev:num from $src:term $[through $stage:term]? to $op:ident requires $policy:term) => do
    `(RelationalFlow.define $id $rev location% $(← transformSource src stage)
      (RelationalFlow.Action.start $op (Project.record (Cohesive.Mapping.identity _))) $policy)

end Cohesive.Portable
