import Cohesive.Portable.Application
import Cohesive.Syntax.Expression
import Cohesive.Syntax.Shape

/-! HTTP projections introduce two lexical scopes. Paths in the outer record
start at the root. The order key and each child field start at the item.
The expansion contains typed selectors only, never a user callback. -/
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
/-- Select a field using a literal output name. -/
syntax ident ":=" ident ("[" "*" "]" "." ident)* : viewColumn
/-- Use a label supplied by a reusable Lean declaration. -/
syntax "[" ident "]" ":=" ident ("[" "*" "]" "." ident)* : viewColumn
/-- Permit both comma-separated and vertical records. -/
syntax viewColumn ","? : viewEntry
/-- Bind each collection element for ordering and projection. -/
syntax "for" ident "in" ident &"orderBy" ident "=>" "{" viewEntry+ "}" : viewItems
/-- Return the projected array. -/
syntax viewItems : viewBody
/-- Return parent fields followed by one named array. -/
syntax "{" (atomic(viewEntry))* ident ":=" viewItems "}" : viewBody

private def viewKeyword := Parser.nonReservedSymbol "view" (includeIdent := true)

/-- Build an HTTP view with a single ordered collection and explicit response limits. -/
scoped syntax:lead atomic(viewKeyword ident "fun") ident "=>" viewBody
  &"maxRows" term:max &"maxBytes" term:max : term

private def scopedPath (binder source : Ident) : MacroM Ident := do
  let (receiver, path) ← ExpressionSyntax.splitField source "expected a scoped field selection"
  unless binder.getId == receiver.getId do
    Macro.throwErrorAt source s!"expected a field of '{binder.getId}'"
  return path

private def viewColumns (binder : Ident) (fields : Array (TSyntax `viewEntry)) : MacroM Term := do
  let mut names : Array Ident := #[]
  let mut columns : Array Term := #[]
  for entry in fields do
    let field ← match entry with
      | `(viewEntry| $field:viewColumn,) | `(viewEntry| $field:viewColumn) => pure field
      | _ => Macro.throwErrorAt entry "expected a view field"
    let (label, source, more) ← match field with
      | `(viewColumn| $name:ident := $p:ident $[ [*].$tail:ident ]*) => do
        names := names.push name
        pure (quote (Schema.label name), p, tail)
      | `(viewColumn| [$name:ident] := $p:ident $[ [*].$tail:ident ]*) =>
        pure ((name : Term), p, tail)
      | _ => Macro.throwUnsupported
    let p ← scopedPath binder source
    columns := columns.push (← withRef source
      `(ViewField.mk $label (path% $p $[ [*].$more:ident ]*)))
  Schema.checkFieldNames names
  `([$columns,*])

macro_rules
  | `(view $query:ident fun $root:ident => $body:viewBody maxRows $rows:term maxBytes $bytes:term) => do
    let (parent, items) ← match body with
      | `(viewBody| $items:viewItems) => do pure (← `(none), items)
      | `(viewBody| { $[$fields:viewEntry]* $name:ident := $items:viewItems }) => do
        let selected ← viewColumns root fields
        pure (← `(some ($(quote (Schema.label name)), $selected)), items)
      | _ => Macro.throwUnsupported
    let `(viewItems| for $item:ident in $source:ident orderBy $key:ident =>
        { $[$fields:viewEntry]* }) := items | Macro.throwErrorAt items "expected for ... in ... orderBy ..."
    if item.getId == root.getId then Macro.throwErrorAt item "view item shadows the root"
    let collection ← scopedPath root source
    let order ← scopedPath item key
    let columns ← viewColumns item fields
    `(({ collection := path% $collection, orderBy := path% $order, columns := $columns,
         parent := $parent, maxRows := $rows, maxBytes := $bytes } : HttpView ($query).output))

end Cohesive.Portable
