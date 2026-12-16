import Cohesive.Portable.Application
import Cohesive.Syntax.Expression
import Cohesive.Syntax.Shape

/-! Record projections and ordered views use the same scoped selections.
The final argument of a named projection denotes a lexical row, never
a runtime function call. Inline GETs expand to ordinary endpoint bindings. -/
namespace Cohesive.Portable
open Lean
open scoped Cohesive.ExpressionSyntax

/-- Public label and scoped source selector. -/
declare_syntax_cat viewColumn
/-- A field with an optional separator. -/
declare_syntax_cat viewEntry
/-- An ordered comprehension over the parent collection. -/
declare_syntax_cat viewItems
/-- A nested object or the ordered array alone. -/
declare_syntax_cat viewBody
/-- A named projection specialized by Lean arguments and applied to a lexical row. -/
declare_syntax_cat viewUse
/-- The last argument must be the current binder. -/
syntax ident (colGt term:arg)+ : viewUse
/-- Include all fields of another projection at this point in the record. -/
syntax ".." "(" viewUse ")" : viewColumn
/-- Select a field using a literal output name. -/
syntax ident ":=" ident ("[" "*" "]" "." ident)* : viewColumn
/-- Use a label supplied by a reusable Lean declaration. -/
syntax "[" ident "]" ":=" ident ("[" "*" "]" "." ident)* : viewColumn
/-- Permit both comma-separated and vertical records. -/
syntax viewColumn ","? : viewEntry
/-- Literal selections or a reusable projection applied to the item binder. -/
declare_syntax_cat viewResult
/-- Select fields locally. -/
syntax "{" viewEntry+ "}" : viewResult
/-- Reuse an entire record projection. -/
syntax viewUse : viewResult
/-- Bind each collection element for ordering and projection. -/
syntax "for" ident "in" ident &"orderBy" ident "=>" viewResult : viewItems
/-- Return the projected array. -/
syntax viewItems : viewBody
/-- Return parent fields followed by one named array. -/
syntax "{" (atomic(viewEntry))* ident ":=" viewItems "}" : viewBody

private def viewKeyword := Parser.nonReservedSymbol "view" (includeIdent := true)
private def projectionKeyword := Parser.nonReservedSymbol "projection" (includeIdent := true)

/-- Infer the row from a plan or query, or from an expected RecordProjection type. -/
scoped syntax:lead atomic(projectionKeyword (ident)? "fun") ident "=>" "{" viewEntry+ "}" : term
/-- Capture a catalog query and select an ordered array, optionally inside a record. -/
scoped syntax:lead atomic(viewKeyword ident "fun") ident "=>" viewBody : term
/-- Bind an inline view to a keyed GET inheriting limits unless overridden. -/
scoped syntax:lead atomic("." &"getView") term:max term:max ident ("(" &"limits" ":=" term ")")? "fun" ident "=>" viewBody : term

private def scopedPath (binder source : Ident) : MacroM Ident := do
  let (receiver, path) ← ExpressionSyntax.splitField source "expected a scoped field selection"
  unless binder.getId == receiver.getId do
    Macro.throwErrorAt source s!"expected a field of '{binder.getId}'"
  return path

private def applyProjection (binder : Ident) (use : TSyntax `viewUse) : MacroM Term := do
  let `(viewUse| $fn:ident $args:term*) := use | Macro.throwUnsupported
  let some row := args.back? | Macro.throwUnsupported
  unless row.raw.isIdent && row.raw.getId == binder.getId do
    Macro.throwErrorAt row s!"expected projection applied to '{binder.getId}'"
  let params := args.pop
  `($fn $params*)

private def viewColumns (binder : Ident) (fields : Array (TSyntax `viewEntry)) : MacroM Term := do
  let mut names : Array Ident := #[]
  let mut columns : Array Term := #[]
  for entry in fields do
    let field ← match entry with
      | `(viewEntry| $field:viewColumn,) | `(viewEntry| $field:viewColumn) => pure field
      | _ => Macro.throwErrorAt entry "expected a view field"
    if let `(viewColumn| ..($use:viewUse)) := field then
      let p ← applyProjection binder use
      columns := columns.push (← `(RecordProjection.fields $p))
      continue
    let (label, source, more) ← match field with
      | `(viewColumn| $name:ident := $p:ident $[ [*].$tail:ident ]*) => do
        names := names.push name
        pure (quote (Schema.label name), p, tail)
      | `(viewColumn| [$name:ident] := $p:ident $[ [*].$tail:ident ]*) =>
        pure ((name : Term), p, tail)
      | _ => Macro.throwUnsupported
    let p ← scopedPath binder source
    columns := columns.push (← withRef source
      `([ProjectedField.mk $label (path% $p $[ [*].$more:ident ]*)]))
  Schema.checkFieldNames names
  `(RecordProjection.mk (List.flatten [$columns,*]))

private def itemProjection (item : Ident) (result : TSyntax `viewResult) : MacroM Term := do
  match result with
  | `(viewResult| { $[$fields:viewEntry]* }) => viewColumns item fields
  | `(viewResult| $use:viewUse) => applyProjection item use
  | _ => Macro.throwUnsupported

macro_rules
  | `(projection $[$query:ident]? fun $row:ident => { $[$fields:viewEntry]* }) => do
    let columns ← viewColumns row fields
    match query with
    | some q => `(($columns : RecordProjection ($q).output))
    | none => pure columns
  | `(view $query:ident fun $root:ident => $body:viewBody) => do
    let (parent, items) ← match body with
      | `(viewBody| $items:viewItems) => do pure (← `(none), items)
      | `(viewBody| { $[$fields:viewEntry]* $name:ident := $items:viewItems }) => do
        let selected ← viewColumns root fields
        pure (← `(some ($(quote (Schema.label name)), $selected)), items)
      | _ => Macro.throwUnsupported
    let `(viewItems| for $item:ident in $source:ident orderBy $key:ident => $result:viewResult) :=
      items | Macro.throwErrorAt items "expected for ... in ... orderBy ..."
    if item.getId == root.getId then Macro.throwErrorAt item "view item shadows the root"
    let collection ← scopedPath root source
    let order ← scopedPath item key
    let columns ← itemProjection item result
    `(({ collection := path% $collection, orderBy := path% $order, columns := $columns,
         parent := $parent } : OrderedView $query))
  | `(.getView $name:term $path:term $query:ident $[(limits := $limits:term)]? fun $root:ident => $body:viewBody) => do
    let selected ← match limits with
      | some explicit => pure explicit
      | none => `(({} : ViewLimits))
    `(Endpoint.view $name $path (view $query fun $root => $body) $selected)

end Cohesive.Portable
