import Cohesive.Portable.QueryLower
import Cohesive.Portable.Requirements
import Cohesive.Portable.QueryWire

/-!
# JSON projection of checked logical queries

Only the transport assigns operator tags and operand positions. Both an
embedded query and its standalone export encode the same declaration,
including the declaration's source for diagnostics and revision pins.
-/
namespace Cohesive.Portable.IR.Query
open Lean (Json toJson)

private abbrev Operand := Wire.Expr (List String)

private def term (e : Term k) : Operand := Wire.expression Wire.selection e

private def column : {k : Contract} → Column k → Operand
  | .scalar _, e => term e
  | .object _, field | .optional _, field | .collection _, field => Wire.selection field

private def projection (encode : ∀ {k}, f k → α) :
    Projection f s → List (String × α)
  | .nil => []
  | .cons (name := n) v rest => (n, encode v) :: projection encode rest

private def key : Key k → Operand
  | .scalar e => term e

private def measure : Measure k → Wire.Relational.Measure (List String)
  | .keyField path => .key path
  | .count => .count
  | .countDistinct e => .countDistinct (term e)
  | .sum e => .sum (term e)
  | .min e => .min (term e)
  | .max e => .max (term e)
  | .avgFloor e => .avgFloor (term e)
  | .any e => .any (term e)
  | .all e => .all (term e)
  | .filter p m => .filter (term p) (measure m)

private def observation : Catalog.Observe s k → Wire.Relational.Mode
  | .scalar => .scalar
  | .collect => .collect
  | .existsRow => .exists

-- Nested output types are derived again at admission. They are never legal
-- selectors for unchecked scalar equality or direct optional dereference.
private def resultFields : Shape → Lower Wire.Layout
  | .nil => pure []
  | .field name k rest => do
    let kind ← match k with
      | .scalar kind => Wire.scalarKind kind
      | .object child => do pure (Wire.Kind.object (← resultFields child))
      | .collection child => do pure (Wire.Kind.collection (← resultFields child))
      | .optional child => do pure (Wire.Kind.optional (← resultFields child))
    return (name, kind) :: (← resultFields rest)

private def tree : Node a r → Lower (Wire.Relational.Node (List String) Ref)
  | .scan source => pure (.scan source)
  | .filter input pred => return .filter (← tree input) (term pred)
  | .project input cols => return .project (← tree input) (projection column cols)
  | .leftJoin name left right pred required matched => do
    return .leftJoin name (← tree left) (← tree right) (term pred)
      (projection column required) (projection column matched)
  | .group input keys measures => do
    return .group (← tree input) (projection key keys) (projection measure measures)
  | .bind (b := childParams) name outer child args mode => do
    return .bind name (← tree outer) (← tree child) (← Wire.fields false childParams)
      (projection column args) (observation mode)

/-- Encode the pinned model. Retain dependencies used only by literals,
which cannot be recovered by scanning the input and result shapes. -/
def Document.toWire (doc : Document) : Except String Wire.Relational.QuerySpec := do
  let d := doc.definition
  let build : Lower Wire.Relational.QuerySpec := do
    let entities ← d.sources.mapM Wire.entitySpec
    let params ← Wire.fields false d.params
    let result ← resultFields d.result
    let plan ← tree d.plan
    return {
      query := doc.target, source := doc.source, requires := requirements,
      enums := (← get).toList.map Prod.snd, entities, params, result, plan }
  return (← build.run d.enums).1

/-- Serialize the same projection used by the application envelope. -/
def Document.toJsonModel (doc : Document) : Except String Json := do
  return toJson (← doc.toWire)

end Cohesive.Portable.IR.Query

namespace Cohesive.Catalog

/-- Derive a standalone query artifact. Use `CatalogQuery.lower` to inspect
the typed definition before selecting this transport. -/
def Plan.lowerQuery {db : Catalog} (q : Plan db a r) (id : String) (revision : Nat)
    (source : String) : Except String Lean.Json := do
  let doc ← Portable.IR.Query.lower q id revision source
  Portable.IR.Query.Document.toJsonModel doc

/-- Print one compact definition for the compiler driver to hash and admit. -/
def Plan.exportQuery (q : Plan db a r) (id : String) (revision : Nat) (source : String) : IO Unit := do
  IO.println (← IO.ofExcept (q.lowerQuery id revision source)).compress

end Cohesive.Catalog

/-- Export the exact same named declaration for standalone evaluation or
placement review. The source span and logical fingerprint match the linked
application's embedded query. -/
def Cohesive.Portable.CatalogQuery.exportQuery {db : Cohesive.Catalog}
    {params result : Cohesive.Shape} (q : Cohesive.Portable.CatalogQuery db params result) : IO Unit :=
  q.plan.exportQuery q.id q.revision q.source
