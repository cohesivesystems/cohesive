import Cohesive.Portable.IR
import Cohesive.Syntax.Expression
import Cohesive.Syntax.Shape

namespace Cohesive.Portable
open Lean
open scoped Cohesive.ExpressionSyntax

/-- Declare a versioned point read. Each output name selects one direct field
of the entity. Its contract is inferred from the resolved path. -/
syntax &"query" term:max str num "{" &"select" "{" (ident ":=" ident ","?)+ "}" "}" : term
macro_rules
  | `(query $root:term $id:str $rev:num { select { $[$names:ident := $paths:ident]* } }) => do
    Schema.checkFieldNames names
    -- The entity fixes the input of every path%. Each cons infers its contract
    -- from that path, so the complete projection determines the result shape.
    let mut project ← `(Projection.nil)
    for (name, path) in (names.zip paths).reverse do
      let [`entity, field] := path.getId.eraseMacroScopes.components
        | Macro.throwErrorAt path "expected a direct entity.field selection"
      let p := mkIdentFrom path field
      project ← `(Projection.cons (name := $(quote (Schema.label name))) (path% $p) $project)
    `(IR.PointRead.mk (root := $root) $id $rev _ $project (by decide) (by decide))

end Cohesive.Portable
