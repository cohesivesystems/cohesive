import Cohesive.Syntax.Expression
import Cohesive.Syntax.Shape
import Cohesive.Transitions.Transition

namespace Cohesive.TransitionSyntax
open scoped ExpressionSyntax

/-- Declare a named, versioned event with a typed payload. -/
scoped syntax "event" str num "{" (ident " : " term),* "}" : term
macro_rules
  | `(event $id:str $rev:num { $[$names:ident : $types:term],* }) =>
    `(({ id := $id, revision := $rev, fields := shape { $[$names:ident : $types:term],* } } : EventContract))

/-- Resolve `entity` and `cmd` in a transition expression. An invariant has no command fields. -/
scoped macro "transitionExpr% " e:cohesiveExpr : term =>
  ExpressionSyntax.lower "entity" (some "cmd") e

/-- A complete continuation ending in a return on every branch. -/
declare_syntax_cat transitionBody
/-- Write to the candidate. Later expressions still see the original entity. -/
scoped syntax "set" ident ":=" cohesiveExpr ";"? transitionBody : transitionBody
/-- Append a typed event to the decision in program order. -/
scoped syntax ("publish" <|> "emit") cohesiveExpr ";"? transitionBody : transitionBody
/-- Explicit event identity is mandatory for a multi-contract signature. -/
scoped syntax ("publish" <|> "emit") ident projectionFields ";"? transitionBody : transitionBody
/-- End a successful path with a value of the declared outcome type. -/
scoped syntax "return" cohesiveExpr : transitionBody
/-- Select one complete continuation. Both arms must supply a result. -/
scoped syntax "if" cohesiveExpr "then" "{" transitionBody "}" "else" "{" transitionBody "}" : transitionBody

/-- The same guard prefix and total body are used by all transition forms. -/
declare_syntax_cat transitionProgram
/-- A failed guard ends the decision before any candidate write or emission. -/
scoped syntax ("require" cohesiveExpr "else" cohesiveExpr ";"?)* transitionBody : transitionProgram

open Lean

open Lean.Elab Lean.Elab.Term Lean.Meta in
/-- An unqualified emission is resolved from the declared signature alone.
Preserve existing anonymous expression syntax for legacy transitions. -/
scoped elab "inferredEvent% " value:term:max : term <= expected => do
  let ty ← whnf (← instantiateMVars expected)
  if ty.isAppOfArity ``Emitted 2 then
    let events ← whnf ty.getAppArgs[0]!
    unless events.isAppOfArity ``List.cons 3 do
      throwError "this transition declares no events"
    unless (← whnf events.appArg!).isAppOf ``List.nil do
      throwError "multiple event contracts declared, use publish EventName with a record payload"
    elabTermEnsuringType (← `(Emitted.mk _ $value (by exact List.Mem.head _))) expected
  else
    elabTermEnsuringType value expected

-- Both authoring forms share this total grammar. The resolver differs:
-- standalone actions use fixed roots, named declarations use Lean bindings.
private partial def body (resolve : TSyntax `cohesiveExpr → MacroM Term)
    (b : TSyntax `transitionBody) : MacroM Term := withRef b do
  let go := body resolve
  match b with
  | `(transitionBody| set $p:ident := $v:cohesiveExpr $[;]? $rest:transitionBody) =>
    `(Body.set (path% $p) $(← resolve v) $(← go rest))
  | `(transitionBody| publish $name:ident $fields:projectionFields $[;]? $rest:transitionBody)
  | `(transitionBody| emit $name:ident $fields:projectionFields $[;]? $rest:transitionBody) => do
    let v ← `(cohesiveExpr| $fields:projectionFields)
    `(Body.emit (Emitted.mk $name $(← resolve v) (by decide)) $(← go rest))
  | `(transitionBody| publish $v:cohesiveExpr $[;]? $rest:transitionBody)
  | `(transitionBody| emit $v:cohesiveExpr $[;]? $rest:transitionBody) =>
    `(Body.emit (inferredEvent% ($(← resolve v))) $(← go rest))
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
