import Cohesive.Storage
import Cohesive.Syntax.Relation

/-!
# Named sources for document imports

A declaration expands to ordinary storage imports. Each projection receives
only the raw relations it mentions, in source declaration order. No runtime
registry, aliases or extra catalog definitions survive elaboration.
-/
namespace Cohesive.RelationSyntax
open Lean Storage
open scoped ExpressionSyntax

/-- A scalar assignment, optionally selected from one matching row. -/
declare_syntax_cat importValue
/-- A source-only scalar expression. -/
scoped syntax cohesiveExpr : importValue
/-- The selected relation must supply exactly one match. -/
scoped syntax "lookup" ident "in" ident "where" cohesiveExpr
  "expect" "exactlyOne" "select" cohesiveExpr : importValue
/-- Missing rows use a source-only fallback. Multiple matches always fail. -/
scoped syntax "lookup" ident "in" ident "where" cohesiveExpr
  "expect" "atMostOne" "select" cohesiveExpr "otherwise" cohesiveExpr : importValue

/-- A raw collection in the document. -/
declare_syntax_cat importSource
/-- Source declarations can be vertical or comma-separated. -/
scoped syntax ident ":" &"collection" term:max ","? : importSource
/-- A named assignment in the state or command projection. -/
declare_syntax_cat importAssignment
/-- Projection fields can be vertical or comma-separated. -/
scoped syntax ident ":=" importValue ","? : importAssignment

/-- Seed is already a model keyword. Keep insert and upsert contextual. -/
declare_syntax_cat importVerb
/-- Provision the complete fresh store. -/
scoped syntax &"seed" : importVerb
/-- Invoke a command with explicit subject and retry identity. -/
scoped syntax &"invoke" : importVerb
/-- Installed-store operation. -/
scoped syntax ident : importVerb

/-- One write per projected row. -/
declare_syntax_cat importWrite
/-- Only invoke accepts key and occurrence selectors. Omit the
projection for an exact copy of the entity's non-scope fields. -/
scoped syntax importVerb term:max "from" ident
  ("as" ident ("on" ident &"occurrence" ident)? "{" importAssignment* "}")? : importWrite

private def writeMode : TSyntax `importVerb → MacroM Term
  | `(importVerb| seed) => `(ImportMode.seed)
  | `(importVerb| $verb:ident) =>
    match verb.getId.eraseMacroScopes with
    | `insert => `(ImportMode.insert)
    | `upsert => `(ImportMode.upsert)
    | _ => Macro.throwErrorAt verb "expected seed, insert or upsert"
  | _ => Macro.throwUnsupported

private def sourceRow (sources : Array (Ident × Term)) (name : Ident) : MacroM Term := do
  let some (_, row) := sources.find? (fun (id, _) => Schema.label id == Schema.label name)
    | Macro.throwErrorAt name s!"unknown import source '{Schema.label name}'"
  return row

private def assignment (left : Ident) (value : TSyntax `importValue) :
    MacroM (Term × Option Ident) := withRef value do
  let source := boundExpr left none
  let single := fun (right rel : Ident) (p v : TSyntax `cohesiveExpr) fallback => do
    if left.getId == right.getId then Macro.throwErrorAt right "duplicate row binding"
    let field ← singleField rel p v fallback source (boundExpr left (some right))
    return (field, some rel)
  match value with
  | `(importValue| lookup $r:ident in $rel:ident where $p:cohesiveExpr
       expect exactlyOne select $v:cohesiveExpr) => single r rel p v none
  | `(importValue| lookup $r:ident in $rel:ident where $p:cohesiveExpr
       expect atMostOne select $v:cohesiveExpr otherwise $fallback:cohesiveExpr) =>
    single r rel p v (some fallback)
  | `(importValue| $v:cohesiveExpr) => return (← `(EnrichmentField.value $(← source v)), none)
  | _ => Macro.throwUnsupported

/-- One transaction policy applies to every mapping in the declaration. -/
declare_syntax_cat importTransaction
/-- Select document, row, batch or partition grouping and optional isolation. -/
scoped syntax "atomic" term:max (num)? (&"isolation" term:max)? : importTransaction

/-- Declare raw document arrays once and write each entity from a typed
source. Lookups can refer to other sources regardless of write order. -/
scoped macro "dataImport" "{" scope:(importTransaction)? &"sources" "{" declarations:importSource+ "}"
    writes:importWrite+ "}" : term => do
  let sources ← declarations.mapM fun decl => match decl with
    | `(importSource| $id:ident : collection $row:term,)
    | `(importSource| $id:ident : collection $row:term) => pure (id, row)
    | _ => Macro.throwUnsupported
  Schema.checkFieldNames (sources.map Prod.fst) "import source"
  let mut roots := #[]
  let mut used := #[]
  let mut plans := #[]
  for entry in writes do
    let `(importWrite| $verb:importVerb $entity:term from $src:ident
          $[as $left:ident $[on $subject:ident occurrence $request:ident]? { $fields:importAssignment* } ]?) := entry
      | Macro.throwUnsupported
    let invoke := verb matches `(importVerb| invoke)
    let selectors := subject.join.bind fun k => request.join.map (k, ·)
    unless invoke == selectors.isSome do
      Macro.throwErrorAt verb "only invoke requires 'as row on row.key occurrence row.id'"
    let input ← sourceRow sources src
    let key := Schema.label src
    if roots.contains key then Macro.throwErrorAt src s!"source already mapped '{key}'"
    roots := roots.push key
    let some binder := left | do
      let mode ← writeMode verb
      let copy ← `(seedFrom $(quote key) $entity (input := $input) (Mapping.identity _))
      plans := plans.push (← `({ $copy with mode := $mode, project := ($copy).project }))
      continue
    let columns ← (fields.getD #[]).mapM fun field => match field with
      | `(importAssignment| $name:ident := $value:importValue,)
      | `(importAssignment| $name:ident := $value:importValue) => pure (name, value)
      | _ => Macro.throwUnsupported
    Schema.checkFieldNames (columns.map Prod.fst) "projection"
    let mut deps := #[]
    let mut project ← `(Projection.nil)
    for (name, value) in columns.reverse do
      let (v, dependency) ← assignment binder value
      if let some rel := dependency then
        discard <| sourceRow sources rel
        deps := deps.push (Schema.label rel)
      project ← `(projectField% $name ($v) ($project))
    let mut db ← `(Shape.nil)
    for (id, row) in sources.reverse do
      let label := Schema.label id
      if deps.contains label then
        db ← `(Shape.field $(quote label) (.collection $row) $db)
    used := used ++ deps
    if let some (keyField, idField) := selectors then
      let k ← ExpressionSyntax.scopedPath binder keyField
      let occurrence ← ExpressionSyntax.scopedPath binder idField
      plans := plans.push (← `(invokeFrom $(quote key) $entity (input := $input)
        («catalog» := $db) (path% $k) (path% $occurrence) $project))
    else
      let mode ← writeMode verb
      plans := plans.push (← `(Import.mk $(quote key) $entity $input $db $mode $project none))
  for (name, _) in sources do
    let key := Schema.label name
    unless roots.contains key || used.contains key do
      Macro.throwErrorAt name s!"unused import source '{key}'"
  if let some clause := scope then
    let `(importTransaction| atomic $unit:term $[$size:num]? $[isolation $level:term]?) := clause
      | Macro.throwUnsupported
    let policy ← match size with
      | none => pure unit
      | some n => `($unit $n)
    let iso ← match level with
      | none => `(Portable.IR.Isolation.readCommitted)
      | some value => pure value
    `(([$plans,*] : List Storage.Import).map fun i =>
      { i with scope? := some { unit := $policy, isolation := $iso } })
  else
    `([$plans,*])

end Cohesive.RelationSyntax
