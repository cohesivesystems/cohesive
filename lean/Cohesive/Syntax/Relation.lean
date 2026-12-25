import Cohesive.Syntax.Expression
import Cohesive.Syntax.Shape
import Cohesive.Relations.Plan
import Cohesive.Relations.Datalog
import Cohesive.Relations.RootedProjection

namespace Cohesive.RelationSyntax
open Lean Elab Term Meta
open scoped ExpressionSyntax

/-- Collect the matching rows of an enrichment into a named projection. -/
scoped syntax "collect" projectionFields : cohesiveExpr
/-- Collect from a specified relation using a row predicate and projection. -/
scoped syntax "collect" "from" ident "on" cohesiveExpr "select" projectionFields : cohesiveExpr

/-- Select a value from the unique matching row. -/
scoped syntax "lookup" "from" ident "on" cohesiveExpr "expect" "exactlyOne"
  "select" cohesiveExpr : cohesiveExpr
/-- Use the fallback when no row matches and reject multiple matches. -/
scoped syntax "lookup" "from" ident "on" cohesiveExpr "expect" "atMostOne"
  "select" cohesiveExpr "otherwise" cohesiveExpr : cohesiveExpr
/-- Return the projected list of all matches, including an empty list. -/
scoped syntax "lookup" "from" ident "on" cohesiveExpr "expect" "many"
  "select" projectionFields : cohesiveExpr

/-- Check output field order when an expected shape is known, otherwise infer the label. -/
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
/-- Use the second projection when the optional lookup has no match. -/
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

/-- A single match introduces a second row only for the predicate and
selection. Callers provide the resolvers for their lexical names. -/
def singleField (rel : Ident) (pred matched : TSyntax `cohesiveExpr)
    (fallback : Option (TSyntax `cohesiveExpr))
    (source : TSyntax `cohesiveExpr → MacroM Term := ExpressionSyntax.lower "source" none)
    (both : TSyntax `cohesiveExpr → MacroM Term := ExpressionSyntax.lower "source" (some "lookup")) :
    MacroM Term := do
  let p ← both pred
  let v ← projectWith both matched
  let missing ← match fallback with
    | none => `(none)
    | some f => `(some $(← projectWith source f))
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

/-- Resolve only the aliases in scope at this projection. A right-hand field
cannot occur in the required half, even if both rows share the same shape. -/
def boundExpr (left : Ident) (right : Option Ident) :=
  let resolve := fun (id : Ident) => withRef id do
    let (receiver, p) ← ExpressionSyntax.splitField id "expected alias.field"
    if receiver.getId == left.getId then `(Expr.left (path% $p))
    else if some receiver.getId == right.map (·.getId) then `(Expr.right (path% $p))
    else Macro.throwErrorAt id s!"row '{Schema.label receiver}' is not in scope"
  ExpressionSyntax.lowerWith resolve

private def joinFields (left : Ident) (right : Option Ident)
    (fs : TSyntax `projectionFields) : MacroM Term :=
  buildFields fs fun _ => projectWith (boundExpr left right)

/-- The required and optional record projections of a left join. -/
declare_syntax_cat joinOutput
/-- Project the left row and name the optional match, defaulting to `matched`. -/
scoped syntax "select" projectionFields &"optional" (ident)? projectionFields : joinOutput

private def joinOutputTerms (l r : Ident) (output : TSyntax `joinOutput) :
    MacroM (Term × Term × Term) := do
  if l.getId == r.getId then Macro.throwErrorAt r "duplicate row binding"
  let `(joinOutput| select $required:projectionFields optional $[$name:ident]? $matched:projectionFields) :=
    output | Macro.throwUnsupported
  let label := (name.map Schema.label).getD "matched"
  let a ← joinFields l none required
  let b ← joinFields l (some r) matched
  return (quote label, a, b)

/-- Both references belong to the driving entity. The first fixes the input
key type and the second fixes the joined source, including its partition. -/
scoped macro "relation" db:term:max "{"
    "from" l:ident "in" root:term:max &"whereKey" byKey:term:max
    "leftJoin" r:ident &"via" link:term:max output:joinOutput "}" : term => do
  let (label, a, b) ← joinOutputTerms l r output
  `(Catalog.byReference $db $root $byKey $link $label $a $b)

/- Parameterized catalog queries. A source plan receives the same parameters.
   A nested plan receives only the named argument projection at its binding. -/
/-- Source of a parameterized catalog query. -/
declare_syntax_cat catalogInput
/-- Scan a declared entity in the current catalog. -/
scoped syntax "in" term:max : catalogInput
/-- Compose with a plan that accepts the same parameters. -/
scoped syntax "of" term:max : catalogInput
private def queryInput (db params : Term) (src : TSyntax `catalogInput) : MacroM Term := do
  let base ← match src with
    | `(catalogInput| in $entity:term) => `(Catalog.Plan.scan $entity)
    | `(catalogInput| of $plan:term) => pure plan
    | _ => Macro.throwUnsupported
  `(($base : Catalog.Plan $db $params _))

/-- How to observe a correlated subquery for each outer row. -/
declare_syntax_cat catalogObservation
/-- Require exactly one result row. -/
scoped syntax "scalar" : catalogObservation
/-- Preserve all result rows as a collection. -/
scoped syntax "collect" : catalogObservation
/-- Observe whether at least one row exists. -/
scoped syntax "exists" : catalogObservation
/-- A field of a grouped or global result. -/
declare_syntax_cat catalogMeasure
/-- Select a field from the group key. -/
scoped syntax ident : catalogMeasure
/-- Reduce the rows, optionally filtering inputs to this measure only. -/
scoped syntax ident "(" (cohesiveExpr)? ")" ("where" cohesiveExpr)? : catalogMeasure
/-- Final projection, join or aggregation of a catalog query. -/
declare_syntax_cat catalogOutput
/-- Project fields from each row. -/
scoped syntax "select" projectionFields : catalogOutput
/-- Project matching pairs. An explicit fallback can only see the left row. -/
scoped syntax "join" ident catalogInput "on" cohesiveExpr "select" projectionFields
  (&"otherwise" projectionFields)? : catalogOutput
/-- Preserve unmatched left rows with an absent right projection. -/
scoped syntax "leftJoin" ident catalogInput "on" cohesiveExpr joinOutput : catalogOutput
/-- Reduce groups or the entire input and optionally filter the summaries. -/
scoped syntax ("groupBy" projectionFields &"into" ident)?
  "aggregate" "{" (ident ":=" catalogMeasure),+ "}"
  (&"having" ident "=>" cohesiveExpr)? : catalogOutput

private def reduction (row param : Ident) (key : Option Ident)
    (measure : TSyntax `catalogMeasure) : MacroM Term := withRef measure do
  let lower := boundExpr row (some param)
  match measure with
  | `(catalogMeasure| $id:ident) =>
    let (receiver, path) ← ExpressionSyntax.splitField id "expected a group key or aggregate"
    unless some receiver.getId == key.map (·.getId) do
      Macro.throwErrorAt id "select a group key or reduce the row with an aggregate"
    `(Catalog.Measure.keyField (path% $path))
  | `(catalogMeasure| $op:ident($[$value:cohesiveExpr]?) $[where $cond:cohesiveExpr]?) =>
    let m ← match Schema.label op, value with
      | "count", none => `(Catalog.Measure.count)
      | "countDistinct", some v => `(Catalog.Measure.countDistinct $(← lower v))
      | "sum", some v => `(Catalog.Measure.sum $(← lower v))
      | "min", some v => `(Catalog.Measure.min $(← lower v))
      | "max", some v => `(Catalog.Measure.max $(← lower v))
      | "avgFloor", some v => `(Catalog.Measure.avgFloor $(← lower v))
      | "any", some v => `(Catalog.Measure.any $(← lower v))
      | "all", some v => `(Catalog.Measure.all $(← lower v))
      | _, _ => Macro.throwErrorAt op "unknown aggregate or wrong number of arguments"
    match cond with
    | some pred => `(Catalog.Measure.filter $(← lower pred) $m)
    | none => return m
  | _ => Macro.throwUnsupported

-- Reorder only the invocation projection. Output order is part of the result
-- contract, whereas arguments bind by name at both top-level and child calls.
/-- Named inputs for a parameterized plan. -/
declare_syntax_cat namedArguments
/-- Associate each parameter name with a term for its argument. -/
scoped syntax "{" (ident ":=" term),* "}" : namedArguments
/-- Resolve named arguments in the parameter shape's declaration order. -/
scoped elab "queryArgs%" fs:namedArguments : term <= expected => do
  let `(namedArguments| { $[$names:ident := $values:term],* }) := fs | throwUnsupportedSyntax
  let ty ← whnf (← instantiateMVars expected)
  unless ty.isAppOfArity ``Projection 2 do throwError "expected query arguments"
  let ordered ← Schema.orderFields ty.appArg! names values "query argument"
  let mut result ← `(Projection.nil)
  for (name, value) in ordered.reverse do
    result ← `(Projection.cons (name := $(quote (Schema.label name))) $value $result)
  elabTermEnsuringType result expected

private def argumentsFor (lower : TSyntax `cohesiveExpr → MacroM Term)
    (fs : TSyntax `projectionFields) : MacroM Term := withRef fs do
  let `(projectionFields| { $[$names:ident := $values:cohesiveExpr],* }) := fs
    | Macro.throwUnsupported
  Schema.checkFieldNames names "query argument"
  let exprs ← values.mapM fun v => projectWith lower ⟨v⟩
  `(queryArgs% { $[$names:ident := $exprs],* })

private def distinctBinder (name : Ident) (others : List Ident) : MacroM Unit := do
  if others.any (fun id => id.getId == name.getId) then
    Macro.throwErrorAt name "duplicate query binding"

/-- An independent child bag. A keyed collection orders by optional sequence then
identity, whereas an ordinary collect retains all matches in input order. -/
scoped syntax "collect" "{" "from" ident "in" ident (&"key" ident)?
  "where" cohesiveExpr (&"orderBy" ident &"asc")? "select" projectionFields "}" : cohesiveExpr

/-- Select one scalar by identity. No match yields null, two matches fail. -/
scoped syntax "lookup" &"optional" ident "in" ident &"key" ident &"via" ident
  "select" cohesiveExpr : cohesiveExpr

/-- Correlate a relation without repeating its source, key or selection. -/
scoped syntax "collect" "{" "from" ident &"of" ident "where" cohesiveExpr
  (&"orderBy" ident &"asc")? "}" : cohesiveExpr

private partial def lookupPath (row : Ident) (scope : List Ident)
    (v : TSyntax `cohesiveExpr) : MacroM Term := do
  match v with
  | `(cohesiveExpr| lookup optional $target:ident in $rel:ident key $key:ident
        via $via:ident select $next:cohesiveExpr) =>
    distinctBinder target scope
    let id ← ExpressionSyntax.scopedPath target key
    let ref ← ExpressionSyntax.scopedPath row via
    let rest ← lookupPath target (target :: scope) next
    `(LookupPath.step (path% $rel) (path% $id) (path% $ref) $rest)
  | `(cohesiveExpr| $column:ident) =>
    let field ← ExpressionSyntax.scopedPath row column
    `(LookupPath.field (path% $field))
  | _ => Macro.throwErrorAt v "expected a target column or another optional lookup"

private def childOrder (child : Ident) (order : Option Ident) : MacroM Term := do
  let some column := order | `(none)
  let sequence ← ExpressionSyntax.scopedPath child column
  `(some (path% $sequence))

private partial def relationFields (row : Ident) (parent : Option Ident)
    (fields : TSyntax `projectionFields) : MacroM Term :=
  buildFields fields fun _ v => do
    let scope := row :: parent.toList
    match v with
    | `(cohesiveExpr| lookup optional $_:ident in $_:ident key $_:ident via $_:ident select $_:cohesiveExpr) =>
      `(EnrichmentField.optional $(← lookupPath row scope v))
    | `(cohesiveExpr| collect { from $child:ident of $selection:ident
          where $condition:cohesiveExpr $[orderBy $order:ident asc]? }) =>
      distinctBinder child scope
      let pred ← boundExpr row (some child) condition
      `(Rooted.Relation.collectRows $selection $pred $(← childOrder child order))
    | `(cohesiveExpr| collect { from $child:ident in $rel:ident $[key $identity:ident]?
          where $condition:cohesiveExpr $[orderBy $order:ident asc]? select $items:projectionFields }) =>
      distinctBinder child scope
      let pred ← boundExpr row (some child) condition
      match identity, order with
      | none, none => do
        let item ← joinFields row (some child) items
        `(EnrichmentField.gather (path% $rel) $pred $item)
      | some k, _ => do
        let item ← relationFields child (some row) items
        let childKey ← ExpressionSyntax.scopedPath child k
        `(EnrichmentField.keyed (path% $rel) (path% $childKey) $pred $(← childOrder child order)
            (ChildProjection.ofFields $item))
      | _, _ => Macro.throwErrorAt v "orderBy requires a child key"
    | _ => `(EnrichmentField.value $(← projectWith (boundExpr row parent) v))

/-- A keyed relation can be evaluated on its own or collected by another
relation. Only an inline selection has a lexical parent. -/
scoped macro "relation" db:term:max "{" "from" row:ident "in" input:ident
    &"key" key:ident "select" fields:projectionFields "}" : term => do
  let id ← ExpressionSyntax.scopedPath row key
  let projected ← relationFields row none fields
  `(Rooted.Relation.mk (db := $db) (path% $input) (path% $id) $projected)

/-- Direction belongs to each key, including its exclusive continuation. -/
declare_syntax_cat pageDirection
private def ascKeyword := Parser.nonReservedSymbol "asc" (includeIdent := true)
private def descKeyword := Parser.nonReservedSymbol "desc" (includeIdent := true)
/-- Smaller values first. -/
scoped syntax ascKeyword : pageDirection
/-- Larger values first. -/
scoped syntax descKeyword : pageDirection

/-- A result selector paired with an optional invocation parameter. -/
declare_syntax_cat pageOrdering
/-- Backtrack before the next clause so `limit` remains an ordinary identifier. -/
scoped syntax atomic(ident pageDirection) (&"after" ident)? : pageOrdering

private def pageKeyword := Parser.nonReservedSymbol "page" (includeIdent := true)

/-- Order the result of a catalog plan. Either all keys have a matching
`after` parameter, or none do and an optional offset follows the limit.
The two binders are lexical names only. Elaboration produces `Plan.page`. -/
scoped syntax:lead (name := pageTerm) atomic(pageKeyword term:max "fun") ident ident "=>" "{"
  &"orderBy" pageOrdering+ &"limit" term:max (&"offset" term:max)? "}" : term

@[term_elab pageTerm] private def elabPage : TermElab := fun stx _ => do
  let `(page $input:term fun $row:ident $args:ident => {
    orderBy $[$entries:pageOrdering]* limit $count:term $[offset $skip:term]? }) := stx
    | throwUnsupportedSyntax
  liftMacroM <| distinctBinder args [row]
  let plan ← elabTerm input none
  let some ty ← whnfUntil (← instantiateMVars (← inferType plan)) ``Catalog.Plan
    | throwErrorAt input "expected a catalog plan"
  let #[_, params, result] := ty.getAppArgs | throwErrorAt input "expected a catalog plan"
  let mut keys : Array Term := #[]
  let mut seen : Array Name := #[]
  let mut seek := false
  for entry in entries do
    let `(pageOrdering| $field:ident $dir:pageDirection $[after $arg:ident]?) := entry
      | throwUnsupportedSyntax
    let path ← liftMacroM <| ExpressionSyntax.scopedPath row field
    if seen.contains path.getId then throwErrorAt field "duplicate page key '{field.getId}'"
    if seen.isEmpty then seek := arg.isSome
    else if seek != arg.isSome then throwErrorAt entry "supply after on every page key or none"
    seen := seen.push path.getId
    let (selector, kind) ← ExpressionSyntax.resolvePath path result
    let ctor ← if ← isDefEq kind (mkConst ``integer) then `(Catalog.PageKey.number)
      else if ← isDefEq kind (mkConst ``text) then `(Catalog.PageKey.string)
      else throwErrorAt field "page keys must be required integer or text fields"
    let direction ← match dir with
      | `(pageDirection| asc) => `(Catalog.Direction.asc)
      | `(pageDirection| desc) => `(Catalog.Direction.desc)
      | _ => throwUnsupportedSyntax
    let boundary ← match arg with
      | none => `(none)
      | some id => do
        let parameter ← liftMacroM <| ExpressionSyntax.scopedPath args id
        let (cursor, actual) ← ExpressionSyntax.resolvePath parameter params
        unless ← isDefEq actual kind do
          throwErrorAt id "after parameter '{id.getId}' must match the type of '{field.getId}'"
        `(some $cursor)
    keys := keys.push (← withRef entry `($ctor $selector $direction $boundary))
  if seek then
    if let some offset := skip then throwErrorAt offset "cannot combine offset with after"
  let offset ← match skip with | some n => pure n | none => `(0)
  let spec ← `(Catalog.Page.mk [$keys,*] $count $offset)
  let specType := mkApp (mkConst ``Catalog.Page) (mkApp2 (mkConst ``Catalog.PageKey) result params)
  mkAppM ``Catalog.Plan.page #[plan, ← elabTermEnsuringType spec specType]

private def sumKeyword := Parser.nonReservedSymbol "windowSum" (includeIdent := true)

/-- Append a partition total, or a strict prefix sum when ordered. A window
does not reorder its input. The caller must specify a unique order per partition. -/
scoped syntax:lead (name := sumTerm) atomic(sumKeyword term:max "fun") ident "=>" "{"
  ident ":=" ident &"partitionBy" "[" ident,* "]" (&"orderBy" pageOrdering+)? "}" : term

@[term_elab sumTerm] private def elabSum : TermElab := fun stx expected => do
  let `(windowSum $input:term fun $row:ident => {
      $name:ident := $value:ident partitionBy [$parts:ident,*] $[orderBy $entries:pageOrdering*]? }) := stx
    | throwUnsupportedSyntax
  let plan ← elabTerm input none
  let some ty ← whnfUntil (← instantiateMVars (← inferType plan)) ``Catalog.Plan
    | throwErrorAt input "expected a catalog plan"
  let #[_, _, result] := ty.getAppArgs | throwUnsupportedSyntax
  let mut seen := #[]
  let mut keys : Array Term := #[]
  let mut fields := parts.getElems.map fun p => (p, false)
  for e in entries.getD #[] do
    let `(pageOrdering| $field:ident $dir:pageDirection) := e
      | throwErrorAt e "a sum has no cursor boundary"
    fields := fields.push (field, ← match dir with
      | `(pageDirection| desc) => pure true
      | _ => pure false)
  for (field, desc) in fields do
    let path ← liftMacroM <| ExpressionSyntax.scopedPath row field
    if seen.contains path.getId then throwErrorAt field "duplicate window key"
    seen := seen.push path.getId
    let (selector, kind) ← ExpressionSyntax.resolvePath path result
    let ctor ← if ← isDefEq kind (mkConst ``integer) then `(Catalog.PageKey.number)
      else if ← isDefEq kind (mkConst ``text) then `(Catalog.PageKey.string)
      else throwErrorAt field "expected an integer or text window key"
    let direction ← if desc then `(Catalog.Direction.desc) else `(Catalog.Direction.asc)
    keys := keys.push (← `($ctor $selector $direction none))
  let field ← liftMacroM <| ExpressionSyntax.scopedPath row value
  let ks := keys.take parts.getElems.size
  let os := keys.extract parts.getElems.size keys.size
  elabTerm (← `(Catalog.Plan.sumOver $(quote (Schema.label name)) $input (path% $field)
    [$ks,*] [$os,*])) expected

/-- Grouped queries and derived tables. In a binding such as
`with totals := scalar demand { sku := r.sku }`, later fields use `r.totals`. -/
scoped syntax "relation" term:max "fun" ident ":" term:max "=>" "{"
  "from" ident catalogInput ("where" cohesiveExpr)?
  ("with" ident ":=" catalogObservation term:max projectionFields)* catalogOutput "}" : term

macro_rules
  | `(relation $db:term fun $param:ident : $params:term => {
        from $row:ident $src:catalogInput $[where $pred:cohesiveExpr]?
        $[with $names:ident := $modes:catalogObservation $children:term $args:projectionFields]*
        $output:catalogOutput }) => do
    distinctBinder row [param]
    let fields := joinFields row (some param)
    let lower := boundExpr row (some param)
    let mut input ← queryInput db params src
    if let some condition := pred then
      input ← `(Catalog.Plan.filter $input $(← lower condition))
    for name in names, mode in modes, child in children, arguments in args do
      let observation ← match mode with
        | `(catalogObservation| scalar) => `(Catalog.Observe.scalar)
        | `(catalogObservation| collect) => `(Catalog.Observe.collect)
        | `(catalogObservation| exists) => `(Catalog.Observe.existsRow)
        | _ => Macro.throwErrorAt mode "expected scalar, collect or exists"
      input ← `(Catalog.Plan.bind $(quote (Schema.label name)) $input $child
        $(← argumentsFor lower arguments) $observation)
    match output with
    | `(catalogOutput| join $other:ident $rhs:catalogInput on $test:cohesiveExpr
        select $fs:projectionFields $[otherwise $fallback:projectionFields]?) => do
      distinctBinder other [row, param]
      let right ← queryInput db params rhs
      let onRow ← boundExpr row (some other) test
      let miss ← match fallback with
        | none => `(none)
        | some columns => `(some $(← joinFields row none columns))
      `(Catalog.Plan.join $input $right $onRow $(← joinFields row (some other) fs) $miss)
    | `(catalogOutput| leftJoin $other:ident $rhs:catalogInput on $test:cohesiveExpr $out:joinOutput) =>
      distinctBinder other [param]
      let (label, a, b) ← joinOutputTerms row other out
      let right ← queryInput db params rhs
      let onRow ← boundExpr row (some other) test
      `(Catalog.Plan.leftJoin $label $input $right $onRow $a $b)
    | `(catalogOutput| select $fs:projectionFields) =>
      `(Catalog.Plan.project $input $(← fields fs))
    | `(catalogOutput| $[groupBy $keys:projectionFields into $key:ident]?
          aggregate { $[$labels:ident := $measures:catalogMeasure],* }
          $[having $result:ident => $condition:cohesiveExpr]?) =>
      let mut byFields ← `(Projection.nil)
      if let some fs := keys then
        let some alias := key | Macro.throwUnsupported
        distinctBinder alias [row, param]
        if let `(projectionFields| {}) := fs then
          Macro.throwErrorAt fs "omit groupBy for a global aggregate"
        byFields ← buildFields fs fun _ v => do `(Catalog.KeyField.scalar $(← lower v))
      Schema.checkFieldNames labels "projection"
      let mut summary ← `(Projection.nil)
      for (label, m) in (labels.zip measures).reverse do
        let v ← reduction row param key ⟨m⟩
        summary ← `(projectField% $(⟨label⟩) ($v) ($summary))
      let grouped ← `(Catalog.Plan.group $input $byFields $summary)
      if let some test := condition then
        let some alias := result | Macro.throwUnsupported
        distinctBinder alias [param]
        return ← `(Catalog.Plan.filter $grouped $(← boundExpr alias (some param) test))
      return grouped
    | _ => Macro.throwUnsupported

/-- Evaluate with named inputs checked against the declared parameter shape. -/
scoped macro "runQuery" plan:term:max snapshot:term:max partition:term:max
    args:projectionFields : term => do
  let values ← argumentsFor
    (ExpressionSyntax.lowerWith fun id => Macro.throwErrorAt id "expected a closed argument") args
  `(Catalog.Plan.run $plan $snapshot $partition $values)

/-- A positive query over snapshot or temporal inputs. -/
declare_syntax_cat relationBody
/-- Read all input rows. -/
scoped syntax "scan" : relationBody
/-- Optionally filter the source before projecting its rows. -/
scoped syntax "from" term:max ("where" cohesiveExpr)? "select" projectionFields : relationBody
/-- Project pairs of rows satisfying the join predicate. -/
scoped syntax "from" term:max "join" term:max "on" cohesiveExpr
  "select" projectionFields : relationBody

/-- Bind a named row over a snapshot query or a temporal relation. -/
scoped syntax atomic("from" ident "in") term:max ("where" cohesiveExpr)?
  "select" projectionFields : relationBody

/-- A reusable selection. The binder has an input shape but no source identity. -/
scoped syntax "relation" "fun" ident ":" term:max "=>" "{" ("where" cohesiveExpr)?
  "select" projectionFields "}" : term

private def selection (row : Ident) (condition : Option (TSyntax `cohesiveExpr))
    (fs : TSyntax `projectionFields) : MacroM (Term × Term) := do
  let pred ← match condition with
    | some test => boundExpr row none test
    | none => `(Expr.lit (k := flag) true)
  return (pred, ← joinFields row none fs)

/-- Positive relational queries over snapshot and temporal sources. -/
scoped syntax "relation" "{" relationBody "}" : term

macro_rules
  | `(relation { from $row:ident in $src:term $[where $p:cohesiveExpr]? select $fs:projectionFields }) => do
    let (pred, columns) ← selection row p fs
    `(($src).select $pred $columns)
  | `(relation fun $row:ident : $s:term => { $[where $p:cohesiveExpr]? select $fs:projectionFields }) => do
    let (pred, columns) ← selection row p fs
    `(Transform.mk (input := $s) $pred $columns)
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
