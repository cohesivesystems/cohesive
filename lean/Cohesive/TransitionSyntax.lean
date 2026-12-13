import Lean
import Cohesive.Transition

namespace Cohesive.TransitionSyntax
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
    unless obj.isAppOfArity ``Contract.object 1 do
      throwErrorAt id "cannot select '{segment}' from a scalar"
    let (child, next) ← findField obj.appArg! segment.toString
    result ← `(Path.down $result $child)
    contract := next
  elabTermEnsuringType result expected

declare_syntax_cat transitionExpr
scoped syntax ident : transitionExpr
scoped syntax str : transitionExpr
scoped syntax num : transitionExpr
scoped syntax "-" num : transitionExpr
scoped syntax &"true" : transitionExpr
scoped syntax &"false" : transitionExpr
scoped syntax "(" transitionExpr ")" : transitionExpr
scoped syntax "expr" "(" term ")" : transitionExpr
scoped syntax:65 transitionExpr:65 " + " transitionExpr:66 : transitionExpr
scoped syntax:50 transitionExpr:51 " == " transitionExpr:51 : transitionExpr
scoped syntax:50 transitionExpr:51 " <= " transitionExpr:51 : transitionExpr
scoped syntax:35 transitionExpr:36 " && " transitionExpr:35 : transitionExpr

scoped syntax "transitionExpr% " transitionExpr : term
macro_rules
  | `(transitionExpr% true) => `(Expr.lit (k := flag) true)
  | `(transitionExpr% false) => `(Expr.lit (k := flag) false)
  | `(transitionExpr% $v:str) => `(Expr.lit (k := text) $v)
  | `(transitionExpr% - $v:num) => `(Expr.lit (k := integer) (-$v))
  | `(transitionExpr% $v:num) => `(Expr.lit (k := integer) $v)
  | `(transitionExpr% expr($v:term)) => pure v
  | `(transitionExpr% ($v:transitionExpr)) => `(transitionExpr% $v)
  | `(transitionExpr% $id:ident) => do
    let root :: fields@(_ :: _) := id.getId.components
      | Macro.throwErrorAt id "expected entity.field or cmd.field"
    let p := mkIdentFrom id (fields.foldl Name.append .anonymous)
    match root.toString with
    | "entity" => `(Expr.left (path% $p))
    | "cmd" => `(Expr.right (path% $p))
    | _ => Macro.throwErrorAt id "expected entity.field or cmd.field"
  | `(transitionExpr% $a:transitionExpr + $b:transitionExpr) =>
    `(Expr.add (transitionExpr% $a) (transitionExpr% $b))
  | `(transitionExpr% $a:transitionExpr == $b:transitionExpr) =>
    `(Expr.eq (transitionExpr% $a) (transitionExpr% $b))
  | `(transitionExpr% $a:transitionExpr <= $b:transitionExpr) =>
    `(Expr.le (transitionExpr% $a) (transitionExpr% $b))
  | `(transitionExpr% $a:transitionExpr && $b:transitionExpr) =>
    `(Expr.both (transitionExpr% $a) (transitionExpr% $b))

-- A branch is terminal. Both arms must contain a complete body.
declare_syntax_cat transitionBody
scoped syntax "set" ident ":=" transitionExpr ";" transitionBody : transitionBody
scoped syntax "emit" transitionExpr ";" transitionBody : transitionBody
scoped syntax "return" transitionExpr : transitionBody
scoped syntax "if" transitionExpr "then" "{" transitionBody "}" "else" "{" transitionBody "}" : transitionBody

scoped syntax "transitionBody% " transitionBody : term
macro_rules
  | `(transitionBody% set $p:ident := $v:transitionExpr; $b:transitionBody) =>
    `(Body.set (path% $p) (transitionExpr% $v) (transitionBody% $b))
  | `(transitionBody% emit $v:transitionExpr; $b:transitionBody) =>
    `(Body.emit (transitionExpr% $v) (transitionBody% $b))
  | `(transitionBody% return $v:transitionExpr) => `(Body.ret (transitionExpr% $v))
  | `(transitionBody% if $p:transitionExpr then { $a:transitionBody } else { $b:transitionBody }) =>
    `(Body.branch (transitionExpr% $p) (transitionBody% $a) (transitionBody% $b))

/-- Author a typed transition with ordered guards and a total body. -/
scoped syntax "transition" "{" ("require" transitionExpr "else" transitionExpr ";")* transitionBody "}" : term
macro_rules
  | `(transition { $[require $ps:transitionExpr else $rs:transitionExpr;]* $b:transitionBody }) =>
    `(Transition.mk [$[((transitionExpr% $ps), (transitionExpr% $rs))],*] (transitionBody% $b))

end Cohesive.TransitionSyntax
