import Lean
import Cohesive.Model.Validation

namespace Cohesive
open Lean

/-- A portable label keeps the author's spelling, independent of the macro
that supplied it. Lean quotation marks around a dotted label are syntax.
Variable references retain their scopes separately. -/
def Schema.label (id : Ident) : String := id.getId.eraseMacroScopes.toString (escape := false)

/-- Report duplicate labels at the second declaration in a schema, shape or selection.
The declaration supplies the noun used in diagnostics. -/
def Schema.checkFieldNames (names : Array (TSyntax `ident)) (kind := "field") : MacroM Unit := do
  let mut seen : List String := []
  for name in names do
    let key := Schema.label name
    if seen.contains key then Macro.throwErrorAt name s!"duplicate {kind} '{key}'"
    seen := key :: seen

open Lean.Elab Lean.Elab.Term Lean.Meta in
/-- Match an input record by name and return its terms in schema order.
Query arguments and literal rows share this rule. Output projections retain
their authored order because they define their own output shapes. -/
def Schema.orderFields (shape : Lean.Expr) (names : Array Ident) (values : Array Term)
    (kind : String) : TermElabM (Array (Ident × Term)) := do
  let mut cursor := shape
  let mut remaining := names.zip values
  let mut ordered := #[]
  while true do
    let node ← whnf cursor
    if node.isAppOf ``Shape.nil then break
    unless node.isAppOfArity ``Shape.field 3 do throwError "expected a concrete shape"
    let #[label, _, tail] := node.getAppArgs | unreachable!
    let .lit (.strVal key) ← whnf label | throwError "expected a named field"
    let some i := remaining.findIdx? (fun (n, _) => Schema.label n == key)
      | throwError "missing {kind} '{key}'"
    ordered := ordered.push remaining[i]!
    remaining := remaining.eraseIdxIfInBounds i
    cursor := tail
  if let some (n, _) := remaining[0]? then
    throwErrorAt n "unexpected {kind} '{Schema.label n}'"
  return ordered

/-- Construct a typed record in any field order. Names disappear at elaboration,
leaving the same nested pairs as a positional `Record` in proofs and execution.
The opening brace is part of the token so `row` remains a valid binder. -/
scoped syntax (name := namedRow) "row{" (ident ":=" term),* "}" : term

open Lean.Elab Lean.Elab.Term Lean.Meta in
@[term_elab namedRow] private def elabRow : TermElab := fun stx expected? => do
  let `(row{ $[$names:ident := $values:term],* }) := stx | throwUnsupportedSyntax
  liftMacroM <| Schema.checkFieldNames names "row field"
  let some expected := expected? | throwError "expected a Cohesive record"
  let some ty ← whnfUntil (← instantiateMVars expected) ``Record
    | throwError "expected a Cohesive record"
  let ordered ← Schema.orderFields ty.appArg! names values "row field"
  let mut result ← `(())
  for (_, value) in ordered.reverse do
    result ← `(($value, $result))
  elabTermEnsuringType result expected

namespace Schema
/-- Declare a schema with any mix of ordinary contracts and named refinements. -/
scoped syntax "schema" "{" (ident " : " term),* "}" : term
macro_rules
  | `(schema { $[$names:ident : $types:term],* }) => do
    Schema.checkFieldNames names
    let mut result ← `(Schema.mk Shape.nil [])
    for (name, ty) in (names.zip types).reverse do
      result ← `(Schema.cons $(quote (Schema.label name)) $ty $result)
    return result

end Schema

/-- Expand named fields into ordered Shape constructors, rejecting duplicate names. -/
syntax "shape" "{" (ident " : " term),* "}" : term
macro_rules
  | `(shape { $[$names:ident : $types:term],* }) => do
    let mut result ← `(Shape.nil)
    Schema.checkFieldNames names
    for (name, ty) in (names.zip types).reverse do
      result ← `(Shape.field $(quote (Schema.label name)) $ty $result)
    return result

/-- Declare enum case IDs and optional stable JSON spellings. -/
syntax "enum" str num "{" (ident ("=>" str)?),+ "}" : term
macro_rules
  | `(enum $id:str $rev:num { $[$keys:ident $[=> $wires:str]?],* }) => do
    if id.getString.isEmpty then Macro.throwErrorAt id "expected enum identity"
    if rev.getNat == 0 then Macro.throwErrorAt rev "expected positive enum revision"
    let mut seen := #[]
    let mut tokens := #[]
    let mut cases := #[]
    for key in keys, wire in wires do
      let k := Schema.label key
      let token := (wire.map (·.getString)).getD k
      if seen.contains k then Macro.throwErrorAt key s!"duplicate enum case '{k}'"
      if token.isEmpty then Macro.throwErrorAt key "empty enum wire value"
      if tokens.contains token then Macro.throwErrorAt key s!"duplicate enum wire value '{token}'"
      seen := seen.push k
      tokens := tokens.push token
      cases := cases.push (← `(($(quote k), $(quote token))))
    `(EnumSchema.mk $id $rev [$cases,*] (by decide) (by decide) (by decide))

end Cohesive
