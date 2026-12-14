import Cohesive.Syntax.Expression
import Cohesive.Processes.Process

namespace Cohesive.ProcessSyntax

-- Every edge carries a complete continuation, including rejection and absence.
declare_syntax_cat processBody
scoped syntax "return" cohesiveExpr : processBody
scoped syntax "invoke" term:max "then" "{" processBody "}" "else" "{" processBody "}" : processBody
scoped syntax "if" "exists" term:max "where" cohesiveExpr "then" "{" processBody "}"
  "else" "{" processBody "}" : processBody

/-- Author a finite process over the current entity and an immutable snapshot. -/
scoped syntax "process" "{" processBody "}" : term
macro_rules
  | `(process { return $v:cohesiveExpr }) => do
    `(Process.ret $(← ExpressionSyntax.lower "entity" (some "cmd") v))
  | `(process { invoke $t:term then { $a:processBody } else { $b:processBody } }) =>
    `(Process.invoke $t (process { $a }) (process { $b }))
  | `(process { if exists $q:term where $p:cohesiveExpr then { $a:processBody }
       else { $b:processBody } }) => do
    let pred ← ExpressionSyntax.lower "row" (some "cmd") p
    `(Process.existsRow $q $pred (process { $a }) (process { $b }))

end Cohesive.ProcessSyntax
