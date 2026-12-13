import Cohesive.ExpressionSyntax
import Cohesive.Datalog
import Cohesive.Enrichment

namespace Cohesive.RelationSyntax
open Lean Elab Term Meta
open scoped ExpressionSyntax

declare_syntax_cat projectionFields
scoped syntax "{" (ident ":=" cohesiveExpr),* "}" : projectionFields
scoped syntax projectionFields : cohesiveExpr
scoped syntax "collect" projectionFields : cohesiveExpr

-- Report a misplaced label before it prevents inference of the input bindings.
-- For an inferred intermediate shape, the name instead determines the output.
scoped elab "projectField% " id:ident "(" v:term ")" "(" tail:term ")" : term <= expected => do
  let key := id.getId.toString
  let ty ← whnf (← instantiateMVars expected)
  if ty.isAppOfArity ``Project 3 then
    let shape ← whnf ty.appArg!
    if shape.isAppOfArity ``Shape.field 3 then
      if let .lit (.strVal name) ← whnf shape.getAppArgs[0]! then
        unless name == key do throwErrorAt id "expected projection '{name}', got '{key}'"
    if shape.isAppOf ``Shape.nil then throwErrorAt id "unexpected projection '{key}'"
  elabTermEnsuringType (← `(Project.cons (name := $(quote key)) $v $tail)) expected

private partial def projectFields (left : String) (right : Option String)
    (fields : TSyntax `projectionFields) (collected : Option String := none) : MacroM Term := do
  let `(projectionFields| { $[$names:ident := $values:cohesiveExpr],* }) := fields
    | Macro.throwUnsupported
  let mut result ← `(Project.nil)
  let mut seen : List String := []
  for (name, value) in (names.zip values).reverse do
    let key := name.getId.toString
    if seen.contains key then Macro.throwErrorAt name s!"duplicate projection '{key}'"
    seen := key :: seen
    let v ← match (⟨value⟩ : TSyntax `cohesiveExpr) with
      | `(cohesiveExpr| collect $_:projectionFields) =>
        if collected != some key then
          Macro.throwErrorAt name "collect requires a top-level field in an expect many enrichment"
        `(Expr.right Path.here)
      | `(cohesiveExpr| $nested:projectionFields) =>
        `(Project.record $(← projectFields left right nested))
      | _ => ExpressionSyntax.lower left right ⟨value⟩
    result ← `(projectField% $(⟨name⟩) ($v) ($result))
  return result

/-- A single-input projection with a named source binding. -/
scoped macro "mapping" fs:projectionFields : term =>
  projectFields "source" none fs

/-- A checked lookup with an explicit policy for missing rows. -/
scoped syntax "enrichment" "{" "on" cohesiveExpr "expect" "exactlyOne"
  "select" projectionFields "}" : term
scoped syntax "enrichment" "{" "on" cohesiveExpr "expect" "atMostOne"
  "select" projectionFields "otherwise" projectionFields "}" : term

private def enrich (pred : TSyntax `cohesiveExpr) (fields : TSyntax `projectionFields)
    (fallback : Option (TSyntax `projectionFields)) : MacroM Term := do
  let p ← ExpressionSyntax.lower "source" (some "lookup") pred
  let matched ← projectFields "source" (some "lookup") fields
  let missing ← match fallback with
    | none => `(none)
    | some fs => `(some $(← projectFields "source" none fs))
  `(Enrichment.mk $p $matched $missing)

macro_rules
  | `(enrichment { on $p:cohesiveExpr expect exactlyOne select $fs:projectionFields }) =>
    enrich p fs none
  | `(enrichment { on $p:cohesiveExpr expect atMostOne select $fs:projectionFields
        otherwise $fallback:projectionFields }) => enrich p fs (some fallback)

/-- The outer fields see only the source. The collected item sees both
bindings. The generated proof ties its named destination to the computed list. -/
scoped macro "enrichment" "{" "on" pred:cohesiveExpr "expect" "many"
    "select" fs:projectionFields "}" : term => do
  let `(projectionFields| { $[$names:ident := $values:cohesiveExpr],* }) := fs
    | Macro.throwUnsupported
  let names : Array Ident := names.map fun n => ⟨n⟩
  let values : Array (TSyntax `cohesiveExpr) := values.map fun v => ⟨v⟩
  let mut selected := none
  for name in names, value in values do
    if let `(cohesiveExpr| collect $fields:projectionFields) := value then
      if selected.isSome then Macro.throwErrorAt name "expected one collected field"
      selected := some (name, fields)
  let some (name, fields) := selected
    | Macro.throwErrorAt fs "expected a collected field"
  let p ← ExpressionSyntax.lower "source" (some "lookup") pred
  let item ← projectFields "source" (some "lookup") fields
  let output ← projectFields "source" none fs (some name.getId.toString)
  `(CollectionEnrichment.mk _ (path% $name) $p $item $output rfl)

declare_syntax_cat relationBody
scoped syntax "scan" : relationBody
scoped syntax "from" term:max ("where" cohesiveExpr)? "select" projectionFields : relationBody
scoped syntax "from" term:max "join" term:max "on" cohesiveExpr
  "select" projectionFields : relationBody

/-- Positive queries over one snapshot. Sources may be scans or other typed queries. -/
scoped syntax "relation" "{" relationBody "}" : term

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

/-- Seed queries are closed. Rule bodies additionally have access to `.facts`,
the current approximation of the head relation. -/
scoped syntax "datalog" "{" ("seed" term:max ";")* ("rule" "{" relationBody "}")+ "}" : term
macro_rules
  | `(datalog { $[seed $seeds:term;]* $[rule { $rules:relationBody }]* }) => do
    let mut queries := #[]
    for q in seeds do queries := queries.push (← `(Query.closed $q))
    for r in rules do queries := queries.push (← `(relation { $r }))
    `(Datalog.mk [$queries,*])

end Cohesive.RelationSyntax
