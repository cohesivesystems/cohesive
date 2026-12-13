import Cohesive.ExpressionSyntax
import Cohesive.Relation

namespace Cohesive.RelationSyntax
open Lean Elab Term Meta

declare_syntax_cat projectionFields
scoped syntax "{" (ident ":=" cohesiveExpr),* "}" : projectionFields

-- Report a misplaced label before it prevents inference of the input bindings.
-- For an inferred intermediate shape, the name instead determines the output.
scoped elab "projectField% " id:ident "(" v:term ")" "(" tail:term ")" : term <= expected => do
  let key := id.getId.toString
  let ty ← instantiateMVars expected
  if ty.isAppOfArity ``Project 3 then
    let shape ← whnf ty.appArg!
    if shape.isAppOfArity ``Shape.field 3 then
      if let .lit (.strVal name) ← whnf shape.getAppArgs[0]! then
        unless name == key do throwErrorAt id "expected projection '{name}', got '{key}'"
    if shape.isAppOf ``Shape.nil then throwErrorAt id "unexpected projection '{key}'"
  elabTermEnsuringType (← `(Project.cons (name := $(quote key)) $v $tail)) expected

private def projectFields (left : String) (right : Option String)
    (fields : TSyntax `projectionFields) : MacroM Term := do
  let `(projectionFields| { $[$names:ident := $values:cohesiveExpr],* }) := fields
    | Macro.throwUnsupported
  let mut result ← `(Project.nil)
  let mut seen : List String := []
  for (name, value) in (names.zip values).reverse do
    let key := name.getId.toString
    if seen.contains key then Macro.throwErrorAt name s!"duplicate projection '{key}'"
    seen := key :: seen
    let v ← ExpressionSyntax.lower left right value
    result ← `(projectField% $(⟨name⟩) ($v) ($result))
  return result

/-- Positive queries over one snapshot. Sources may be scans or other typed queries. -/
scoped syntax "relation" "{" "scan" "}" : term
scoped syntax "relation" "{" "from" term:max ("where" cohesiveExpr)? "select" projectionFields "}" : term
scoped syntax "relation" "{" "from" term:max "join" term:max "on" cohesiveExpr
  "select" projectionFields "}" : term

macro_rules
  | `(relation { scan }) => `(Query.scan)
  | `(relation { from $q:term $[where $p:cohesiveExpr]? select $fs:projectionFields }) => do
    let pred ← match p with
      | some condition => ExpressionSyntax.lower "row" none condition
      | none => `(Expr.lit (k := flag) true)
    `(Query.select $q $pred $(← projectFields "row" none fs))
  | `(relation { from $a:term join $b:term on $p:cohesiveExpr select $fs:projectionFields }) => do
    let pred ← ExpressionSyntax.lower "left" (some "right") p
    `(Query.join $a $b $pred $(← projectFields "left" (some "right") fs))

end Cohesive.RelationSyntax
