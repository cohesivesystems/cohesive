import Cohesive.Model.Entity
import Cohesive.Syntax.Shape
import Cohesive.Syntax.Expression

namespace Cohesive.Entity
open scoped Cohesive.Schema Cohesive.ExpressionSyntax

/-- Resolve identity and partition against the declared schema during elaboration. -/
scoped syntax "entitySchema" str num "{" (ident " : " term),+ "}"
  "identifiedBy" ident "partitionedBy" ident : term
macro_rules
  | `(entitySchema $id:str $rev:num { $[$names:ident : $types:term],* }
      identifiedBy $key:ident partitionedBy $part:ident) => do
    if Schema.label key == Schema.label part then Lean.Macro.throwErrorAt part "identity and partition must differ"
    `(Entity.mk (s := schema { $[$names : $types],* }) $id $rev
      (path% $key) (path% $part) (by decide))

end Cohesive.Entity
