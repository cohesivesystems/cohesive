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

/-- Lower a body without adding guards. The enclosing transition supplies the bindings. -/
scoped syntax "transitionBody% " transitionBody : term
macro_rules
  | `(transitionBody% set $p:ident := $v:cohesiveExpr $[;]? $b:transitionBody) =>
    `(Body.set (path% $p) (transitionExpr% $v) (transitionBody% $b))
  | `(transitionBody% emit $v:cohesiveExpr $[;]? $b:transitionBody) =>
    `(Body.emit (transitionExpr% $v) (transitionBody% $b))
  | `(transitionBody% return $v:cohesiveExpr) => `(Body.ret (transitionExpr% $v))
  | `(transitionBody% if $p:cohesiveExpr then { $a:transitionBody } else { $b:transitionBody }) =>
    `(Body.branch (transitionExpr% $p) (transitionBody% $a) (transitionBody% $b))

/-- Author a typed transition with ordered guards and a total body. -/
scoped syntax "transition" "{" ("require" cohesiveExpr "else" cohesiveExpr ";"?)* transitionBody "}" : term
macro_rules
  | `(transition { $[require $ps:cohesiveExpr else $rs:cohesiveExpr $[;]?]* $b:transitionBody }) =>
    `(Transition.mk [$[((transitionExpr% $ps), (transitionExpr% $rs))],*] (transitionBody% $b))

end Cohesive.TransitionSyntax
