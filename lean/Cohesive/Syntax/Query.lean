import Cohesive.Portable.IR
import Cohesive.Syntax.Expression
import Cohesive.Syntax.Shape

namespace Cohesive.Entity
open Cohesive.Portable
open Lean
open scoped Cohesive.ExpressionSyntax

/-- A named output. Both comma-separated and multiline projections are valid. -/
declare_syntax_cat pointField
/-- The expression can reference any field on the source entity. -/
syntax ident ":=" cohesiveExpr ","? : pointField

/-- Declare a versioned point read. Infer the result contract from
typed expressions over one snapshot of the entity. -/
scoped macro "query" root:term:max id:str rev:num "{" &"select" "{" items:pointField+ "}" "}" : term => do
  let pairs ← items.mapM fun item => do
    match item with
    | `(pointField| $name:ident := $value:cohesiveExpr)
    | `(pointField| $name:ident := $value:cohesiveExpr,) => pure (name, value)
    | _ => Macro.throwUnsupported
  Schema.checkFieldNames (pairs.map Prod.fst)
  let mut project ← `(Projection.nil)
  for (name, value) in pairs.reverse do
    let e ← ExpressionSyntax.lower "entity" none value
    project ← `(Projection.cons (name := $(quote (Schema.label name))) $e $project)
  `(IR.PointRead.mk (root := $root) $id $rev _ $project (by decide) (by decide))

end Cohesive.Entity
