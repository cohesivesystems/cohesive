import Cohesive.Portable.QueryLower
import Cohesive.Portable.Requirements
import Cohesive.Portable.Lower

/-!
# JSON projection of checked logical queries

Only the transport assigns operator tags and operand positions. Both an
embedded query and its standalone export encode the same declaration,
including the declaration's source for diagnostics and revision pins.
-/
namespace Cohesive.Portable.IR.Query
open Lean (Json toJson)

private def node (tag : String) (children : Array Json) :=
  Json.mkObj [(tag, .arr children)]

private def term (e : Term k) := Wire.expression (Wire.selection toJson) e

private def column : {k : Contract} → Column k → Json
  | .scalar _, e => term e
  | .object _, field | .optional _, field | .collection _, field => Wire.selection toJson field

private def projection (encode : ∀ {k}, f k → Json) :
    Projection f s → List (String × Json)
  | .nil => []
  | .cons (name := n) v rest => (n, encode v) :: projection encode rest

private def key : Key k → Json
  | .scalar e => term e

private def measure : Measure k → Json
  | .keyField path => Json.mkObj [("key", toJson path)]
  | .count => .str "count"
  | .countDistinct e => Json.mkObj [("countDistinct", term e)]
  | .sum e => Json.mkObj [("sum", term e)]
  | .min e => Json.mkObj [("min", term e)]
  | .max e => Json.mkObj [("max", term e)]
  | .avgFloor e => Json.mkObj [("avgFloor", term e)]
  | .any e => Json.mkObj [("any", term e)]
  | .all e => Json.mkObj [("all", term e)]
  | .filter p m => node "filter" #[term p, measure m]

private def observation : Catalog.Observe s k → String
  | .scalar => "scalar"
  | .collect => "collect"
  | .existsRow => "exists"

-- Nested output types are derived again at admission. They are never legal
-- selectors for unchecked scalar equality or direct optional dereference.
private def resultFields : Shape → Lower (List (String × Json))
  | .nil => pure []
  | .field name k rest => do
    let kind ← match k with
      | .scalar kind => Wire.scalarKind kind
      | .object child => do pure (Json.mkObj [("object", toJson (← resultFields child))])
      | .collection child => do pure (Json.mkObj [("collection", toJson (← resultFields child))])
      | .optional child => do pure (Json.mkObj [("optional", toJson (← resultFields child))])
    return (name, kind) :: (← resultFields rest)

private def tree : Node a r → Lower Json
  | .scan source => pure (Json.mkObj [("scan", toJson source)])
  | .filter input pred => return node "filter" #[← tree input, term pred]
  | .project input cols => return node "project" #[← tree input, toJson (projection column cols)]
  | .leftJoin name left right pred required matched => do
    return node "leftJoin" #[.str name, ← tree left, ← tree right, term pred,
      toJson (projection column required), toJson (projection column matched)]
  | .group input keys measures => do
    return node "group" #[← tree input, toJson (projection key keys),
      toJson (projection measure measures)]
  | .bind (b := childParams) name outer child args mode => do
    return node "bind" #[.str name, ← tree outer, ← tree child, toJson (← Wire.fields false childParams),
      toJson (projection column args), .str (observation mode)]

/-- Encode the pinned model. Retain dependencies used only by literals,
which cannot be recovered by scanning the input and result shapes. -/
def Document.toJsonModel (doc : Document) : Except String Json := do
  let d := doc.definition
  let build : Lower Json := do
    let entities ← d.sources.mapM Wire.entitySpec
    return Json.mkObj [
      ("query", toJson doc.target), ("source", .str doc.source),
      ("requires", toJson requirements),
      ("entities", toJson entities), ("params", toJson (← Wire.fields false d.params)),
      ("result", toJson (← resultFields d.result)), ("plan", ← tree d.plan)]
  let (model, enums) ← build.run d.enums
  return model.setObjVal! "enums" (Wire.enumCatalog enums)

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
