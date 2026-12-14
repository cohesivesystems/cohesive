import Lean
import Cohesive.Model.Core

namespace Cohesive.ExpressionSyntax
open Lean Elab Term Meta

-- Resolve each segment against the shape in the expected Path type. Only
-- ordinary Path constructors survive elaboration, including for nested writes.
private def findField (s : Lean.Expr) (field : String) : TermElabM (Term × Lean.Expr) := do
  let mut cursor := s
  let mut found := none
  let mut depth := 0
  while true do
    let node ← whnf cursor
    if node.isAppOf ``Shape.nil then break
    unless node.isAppOfArity ``Shape.field 3 do
      throwError "field lookup requires a concrete shape"
    let #[name, k, rest] := node.getAppArgs | unreachable!
    let .lit (.strVal key) ← whnf name | throwError "expected a literal field name"
    if key == field then
      if found.isSome then throwError "ambiguous field '{field}'"
      found := some (depth, k)
    depth := depth + 1
    cursor := rest
  let some (index, k) := found | throwError "unknown field '{field}'"
  let mut p ← `(Path.here)
  for _ in [:index] do p ← `(Path.next $p)
  return (p, k)

/-- Resolve a dotted field name against the expected `Path` type. -/
scoped elab "path% " id:ident : term <= expected => withRef id do
  let ty ← instantiateMVars expected
  unless ty.isAppOfArity ``Path 2 do throwError "expected a typed Cohesive path"
  let first :: rest := id.getId.components | unreachable!
  let (p, k) ← findField ty.getAppArgs[0]! first.toString
  let mut result := p
  let mut contract := k
  for segment in rest do
    let obj ← whnf contract
    if obj.isAppOfArity ``Contract.collection 1 then
      throwErrorAt id "cannot select '{segment}' directly from a collection"
    unless obj.isAppOfArity ``Contract.object 1 do
      throwErrorAt id "cannot select '{segment}' from a scalar"
    let (child, next) ← findField obj.appArg! segment.toString
    result ← `(Path.down $result $child)
    contract := next
  elabTermEnsuringType result expected

declare_syntax_cat cohesiveExpr
declare_syntax_cat projectionFields
syntax "{" (ident ":=" cohesiveExpr),* "}" : projectionFields
syntax projectionFields : cohesiveExpr
syntax ident : cohesiveExpr
syntax "." ident : cohesiveExpr
syntax str : cohesiveExpr
syntax num : cohesiveExpr
syntax "-" num : cohesiveExpr
syntax &"true" : cohesiveExpr
syntax &"false" : cohesiveExpr
syntax "(" cohesiveExpr ")" : cohesiveExpr
syntax ident "(" term ")" : cohesiveExpr
syntax:65 cohesiveExpr:65 " + " cohesiveExpr:66 : cohesiveExpr
syntax:65 cohesiveExpr:65 " - " cohesiveExpr:66 : cohesiveExpr
syntax:30 cohesiveExpr:31 " || " cohesiveExpr:30 : cohesiveExpr
syntax:50 cohesiveExpr:51 " == " cohesiveExpr:51 : cohesiveExpr
syntax:50 cohesiveExpr:51 " <= " cohesiveExpr:51 : cohesiveExpr
syntax:35 cohesiveExpr:36 " && " cohesiveExpr:35 : cohesiveExpr

/-- Lower the same expression grammar with the bindings available at this use site. -/
partial def lower (left : String) (right : Option String) (e : TSyntax `cohesiveExpr) :
    MacroM Term := withRef e do
  let go := lower left right
  match e with
  | `(cohesiveExpr| { $[$names:ident := $values:cohesiveExpr],* }) => do
    let mut result ← `(Expr.lit (k := object .nil) ())
    for (name, value) in (names.zip values).reverse do
      result ← `(Expr.cons (name := $(quote name.getId.toString)) $(← go value) $result)
    return result
  | `(cohesiveExpr| .$id:ident) =>
    `(Expr.lit (k := enumeration _) (EnumSchema.member _ $(quote id.getId.toString)))
  | `(cohesiveExpr| true) => `(Expr.lit (k := flag) true)
  | `(cohesiveExpr| false) => `(Expr.lit (k := flag) false)
  | `(cohesiveExpr| $v:str) => `(Expr.lit (k := text) $v)
  | `(cohesiveExpr| - $v:num) => `(Expr.lit (k := integer) (-$v))
  | `(cohesiveExpr| $v:num) => `(Expr.lit (k := integer) $v)
  | `(cohesiveExpr| $fn:ident($v:term)) =>
    if fn.getId == `expr then pure v else Macro.throwErrorAt fn "expected expr(...)"
  | `(cohesiveExpr| ($v:cohesiveExpr)) => go v
  | `(cohesiveExpr| $id:ident) =>
    let expected := match right with
      | some r => s!"expected {left}.field or {r}.field"
      | none => s!"expected {left}.field"
    let root :: fields@(_ :: _) := id.getId.components
      | Macro.throwErrorAt id expected
    let p := mkIdentFrom id (fields.foldl Name.append .anonymous)
    if root.toString == left then `(Expr.left (path% $p))
    else if some root.toString == right then `(Expr.right (path% $p))
    else Macro.throwErrorAt id expected
  | `(cohesiveExpr| $a:cohesiveExpr + $b:cohesiveExpr) => `(Expr.add $(← go a) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr - $b:cohesiveExpr) => `(Expr.sub $(← go a) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr || $b:cohesiveExpr) => `(Expr.choose $(← go a) (.lit true) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr == $b:cohesiveExpr) => `(Expr.eq $(← go a) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr <= $b:cohesiveExpr) => `(Expr.le $(← go a) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr && $b:cohesiveExpr) => `(Expr.both $(← go a) $(← go b))
  | _ => Macro.throwUnsupported

end Cohesive.ExpressionSyntax
