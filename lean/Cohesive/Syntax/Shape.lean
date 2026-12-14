import Lean
import Cohesive.Model.Validation

namespace Cohesive
open Lean

/-- A portable label keeps the author's spelling, independent of the macro
that supplied it. Variable references retain their scopes separately. -/
def Schema.label (id : Ident) : String := id.getId.eraseMacroScopes.toString

/-- Report duplicate labels at the second declaration in a schema, shape or selection.
The declaration supplies the noun used in diagnostics. -/
def Schema.checkFieldNames (names : Array (TSyntax `ident)) (kind := "field") : MacroM Unit := do
  let mut seen : List String := []
  for name in names do
    let key := Schema.label name
    if seen.contains key then Macro.throwErrorAt name s!"duplicate {kind} '{key}'"
    seen := key :: seen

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
