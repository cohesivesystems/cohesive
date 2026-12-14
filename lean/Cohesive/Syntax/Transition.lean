import Cohesive.Syntax.Expression
import Cohesive.Transitions.Transition

namespace Cohesive.TransitionSyntax
open scoped ExpressionSyntax

scoped macro "transitionExpr% " e:cohesiveExpr : term =>
  ExpressionSyntax.lower "entity" (some "cmd") e

-- A branch is terminal. Both arms must contain a complete body.
declare_syntax_cat transitionBody
scoped syntax "set" ident ":=" cohesiveExpr ";" transitionBody : transitionBody
scoped syntax "emit" cohesiveExpr ";" transitionBody : transitionBody
scoped syntax "return" cohesiveExpr : transitionBody
scoped syntax "if" cohesiveExpr "then" "{" transitionBody "}" "else" "{" transitionBody "}" : transitionBody

scoped syntax "transitionBody% " transitionBody : term
macro_rules
  | `(transitionBody% set $p:ident := $v:cohesiveExpr; $b:transitionBody) =>
    `(Body.set (path% $p) (transitionExpr% $v) (transitionBody% $b))
  | `(transitionBody% emit $v:cohesiveExpr; $b:transitionBody) =>
    `(Body.emit (transitionExpr% $v) (transitionBody% $b))
  | `(transitionBody% return $v:cohesiveExpr) => `(Body.ret (transitionExpr% $v))
  | `(transitionBody% if $p:cohesiveExpr then { $a:transitionBody } else { $b:transitionBody }) =>
    `(Body.branch (transitionExpr% $p) (transitionBody% $a) (transitionBody% $b))

/-- Author a typed transition with ordered guards and a total body. -/
scoped syntax "transition" "{" ("require" cohesiveExpr "else" cohesiveExpr ";")* transitionBody "}" : term
macro_rules
  | `(transition { $[require $ps:cohesiveExpr else $rs:cohesiveExpr;]* $b:transitionBody }) =>
    `(Transition.mk [$[((transitionExpr% $ps), (transitionExpr% $rs))],*] (transitionBody% $b))

end Cohesive.TransitionSyntax
