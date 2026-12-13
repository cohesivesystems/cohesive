import Lean
import Cohesive.Core

namespace Cohesive
open Lean

/-- Expand named fields into ordered Shape constructors, rejecting duplicate names. -/
syntax "shape" "{" (ident " : " term),* "}" : term
macro_rules
  | `(shape { $[$names:ident : $types:term],* }) => do
    let mut result ← `(Shape.nil)
    let mut seen : List String := []
    for name in names do
      let key := name.getId.toString
      if seen.contains key then
        Macro.throwErrorAt name s!"duplicate field '{key}'"
      seen := key :: seen
    for (name, ty) in (names.zip types).reverse do
      result ← `(Shape.field $(quote name.getId.toString) $ty $result)
    return result

end Cohesive
