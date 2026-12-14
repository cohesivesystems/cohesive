import Cohesive.Syntax.Expression
import Cohesive.Syntax.Shape
import Cohesive.Relations.Catalog
import Cohesive.Relations.Datalog
import Cohesive.Relations.MultiEnrichment

namespace Cohesive.RelationSyntax
open Lean Elab Term Meta
open scoped ExpressionSyntax

scoped syntax "collect" projectionFields : cohesiveExpr
scoped syntax "collect" "from" ident "on" cohesiveExpr "select" projectionFields : cohesiveExpr

scoped syntax "lookup" "from" ident "on" cohesiveExpr "expect" "exactlyOne"
  "select" cohesiveExpr : cohesiveExpr
scoped syntax "lookup" "from" ident "on" cohesiveExpr "expect" "atMostOne"
  "select" cohesiveExpr "otherwise" cohesiveExpr : cohesiveExpr
scoped syntax "lookup" "from" ident "on" cohesiveExpr "expect" "many"
  "select" projectionFields : cohesiveExpr

-- Report a misplaced label before it prevents inference of the input bindings.
-- For an inferred intermediate shape, the name instead determines the output.
scoped elab "projectField% " id:ident "(" v:term ")" "(" tail:term ")" : term <= expected => do
  let key := Schema.label id
  let ty ← whnf (← instantiateMVars expected)
  if ty.isAppOfArity ``Projection 2 then
    let output ← whnf ty.appArg!
    if output.isAppOfArity ``Shape.field 3 then
      if let .lit (.strVal name) ← whnf output.getAppArgs[0]! then
        unless name == key do throwErrorAt id "expected projection '{name}', got '{key}'"
    if output.isAppOf ``Shape.nil then throwErrorAt id "unexpected projection '{key}'"
  elabTermEnsuringType (← `(Projection.cons (name := $(quote key)) $v $tail)) expected

private def buildFields (fields : TSyntax `projectionFields)
    (lower : Ident → TSyntax `cohesiveExpr → MacroM Term) : MacroM Term := do
  let `(projectionFields| { $[$names:ident := $values:cohesiveExpr],* }) := fields
    | Macro.throwUnsupported
  let mut result ← `(Projection.nil)
  Schema.checkFieldNames names "projection"
  for (name, value) in (names.zip values).reverse do
    let v ← lower ⟨name⟩ ⟨value⟩
    result ← `(projectField% $(⟨name⟩) ($v) ($result))
  return result

private partial def projectWith (lower : TSyntax `cohesiveExpr → MacroM Term)
    (value : TSyntax `cohesiveExpr) : MacroM Term := do
  match value with
  | `(cohesiveExpr| $nested:projectionFields) =>
    `(Project.record $(← buildFields nested (fun _ => projectWith lower)))
  | `(cohesiveExpr| collect $_:projectionFields)
  | `(cohesiveExpr| collect from $_:ident on $_:cohesiveExpr select $_:projectionFields) =>
    Macro.throwErrorAt value "collect requires a top-level enrichment field"
  | _ => lower value

private def projectValue (left : String) (right : Option String) :=
  projectWith (ExpressionSyntax.lower left right)

private def projectFields (left : String) (right : Option String)
    (fields : TSyntax `projectionFields) : MacroM Term :=
  buildFields fields (fun _ => projectValue left right)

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
  let output ← buildFields fs fun key value =>
    if key.getId == name.getId then `(Expr.right Path.here)
    else projectValue "source" none value
  `(CollectionEnrichment.mk _ (path% $name) $p $item $output rfl)

private def singleField (rel : Ident) (pred matched : TSyntax `cohesiveExpr)
    (fallback : Option (TSyntax `cohesiveExpr)) : MacroM Term := do
  let p ← ExpressionSyntax.lower "source" (some "lookup") pred
  let v ← projectValue "source" (some "lookup") matched
  let missing ← match fallback with
    | none => `(none)
    | some f => `(some $(← projectValue "source" none f))
  `(EnrichmentField.single (path% $rel) $p $v $missing)

/-- Each named relation supplies its own lookup binding. No cross product
or dependency on the order of the collected fields is introduced. -/
scoped macro "enrichment" "{" "select" fs:projectionFields "}" : term =>
  buildFields fs fun _ value => do
    match value with
    | `(cohesiveExpr| lookup from $rel:ident on $p:cohesiveExpr expect exactlyOne
          select $v:cohesiveExpr) => singleField rel p v none
    | `(cohesiveExpr| lookup from $rel:ident on $p:cohesiveExpr expect atMostOne
          select $v:cohesiveExpr otherwise $f:cohesiveExpr) => singleField rel p v (some f)
    | `(cohesiveExpr| lookup from $rel:ident on $pred:cohesiveExpr expect many select $items:projectionFields)
    | `(cohesiveExpr| collect from $rel:ident on $pred:cohesiveExpr select $items:projectionFields) =>
      let p ← ExpressionSyntax.lower "source" (some "lookup") pred
      let item ← projectFields "source" (some "lookup") items
      `(EnrichmentField.gather (path% $rel) $p $item)
    | _ => `(EnrichmentField.value $(← projectValue "source" none value))

/-- Declare heterogeneous sources once. Names and revisions come from the entities. -/
scoped macro "catalog" "[" roots:term,* "]" : term =>
  `(Catalog.mk [ $[⟨_, $roots⟩],* ] (by decide))

-- Resolve only the aliases in scope at this projection. A right-hand field
-- cannot occur in the required half, even if both rows share the same shape.
private def joinFields (left : Ident) (right : Option Ident)
    (fs : TSyntax `projectionFields) : MacroM Term :=
  let resolve := fun (id : Ident) => withRef id do
    let (receiver, p) ← ExpressionSyntax.splitField id "expected alias.field"
    if receiver.getId == left.getId then `(Expr.left (path% $p))
    else if some receiver.getId == right.map (·.getId) then `(Expr.right (path% $p))
    else Macro.throwErrorAt id s!"row '{Schema.label receiver}' is not in scope"
  buildFields fs fun _ => projectWith (ExpressionSyntax.lowerWith resolve)

/-- Both references belong to the driving entity. The first fixes the input
key type and the second fixes the joined source, including its partition. -/
scoped macro "relation" db:term:max "{"
    "from" l:ident "in" root:term:max &"whereKey" byKey:term:max
    &"leftJoin" r:ident &"via" link:term:max
    "select" required:projectionFields &"optional" matched:projectionFields "}" : term => do
  if l.getId == r.getId then Macro.throwErrorAt r "duplicate row binding"
  let a ← joinFields l none required
  let b ← joinFields l (some r) matched
  `(({ restrictBy := $byKey, link := $link, required := _, matched := _,
       project := $a, projectMatch := $b } : Catalog.LeftJoin $db $root))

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
