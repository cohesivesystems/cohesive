import Cohesive.Syntax.Expression
import Cohesive.Transitions.Transition

namespace Cohesive.TransitionSyntax
open scoped ExpressionSyntax

/-- Resolve `entity` and `cmd` in a transition expression. An invariant has no command fields. -/
scoped macro "transitionExpr% " e:cohesiveExpr : term =>
  ExpressionSyntax.lower "entity" (some "cmd") e

/-- A complete continuation ending in a return on every branch. -/
declare_syntax_cat transitionBody
/-- Write to the candidate. Later expressions still see the original entity. -/
scoped syntax "set" ident ":=" cohesiveExpr ";"? transitionBody : transitionBody
/-- Append a typed event to the decision in program order. -/
scoped syntax "emit" cohesiveExpr ";"? transitionBody : transitionBody
/-- End a successful path with a value of the declared outcome type. -/
scoped syntax "return" cohesiveExpr : transitionBody
/-- Select one complete continuation. Both arms must supply a result. -/
scoped syntax "if" cohesiveExpr "then" "{" transitionBody "}" "else" "{" transitionBody "}" : transitionBody

/-- The same guard prefix and total body are used by all transition forms. -/
declare_syntax_cat transitionProgram
/-- A failed guard ends the decision before any candidate write or emission. -/
scoped syntax ("require" cohesiveExpr "else" cohesiveExpr ";"?)* transitionBody : transitionProgram

open Lean

-- Both authoring forms share this total grammar. The resolver differs:
-- standalone actions use fixed roots, named declarations use Lean bindings.
private partial def body (resolve : TSyntax `cohesiveExpr → MacroM Term)
    (b : TSyntax `transitionBody) : MacroM Term := withRef b do
  let go := body resolve
  match b with
  | `(transitionBody| set $p:ident := $v:cohesiveExpr $[;]? $rest:transitionBody) =>
    let path := mkIdentFrom p p.getId.eraseMacroScopes
    `(Body.set (path% $path) $(← resolve v) $(← go rest))
  | `(transitionBody| emit $v:cohesiveExpr $[;]? $rest:transitionBody) =>
    `(Body.emit $(← resolve v) $(← go rest))
  | `(transitionBody| return $v:cohesiveExpr) => `(Body.ret $(← resolve v))
  | `(transitionBody| if $p:cohesiveExpr then { $a:transitionBody } else { $b:transitionBody }) =>
    `(Body.branch $(← resolve p) $(← go a) $(← go b))
  | _ => Macro.throwUnsupported

/-- Resolve guards in declaration order and lower both branches to the
same typed decision IR used by the reference interpreter and verifier. -/
def lower (resolve : TSyntax `cohesiveExpr → MacroM Term)
    (program : TSyntax `transitionProgram) : MacroM Term := do
  let `(transitionProgram| $[require $ps:cohesiveExpr else $rs:cohesiveExpr $[;]?]* $b:transitionBody) := program
    | Macro.throwUnsupported
  let guards ← (ps.zip rs).mapM fun (p, r) => do
    `(($(← resolve p), $(← resolve r)))
  `(Cohesive.Transition.mk [$guards,*] $(← body resolve b))

/-- Lower a body without adding guards. The enclosing transition supplies the bindings. -/
scoped macro "transitionBody% " b:transitionBody : term =>
  body (ExpressionSyntax.lower "entity" (some "cmd")) b

/-- Author a typed transition with ordered guards and a total body. -/
scoped macro "transition" "{" program:transitionProgram "}" : term =>
  lower (ExpressionSyntax.lower "entity" (some "cmd")) program

end Cohesive.TransitionSyntax
