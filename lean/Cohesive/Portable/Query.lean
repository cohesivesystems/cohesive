import Cohesive.Portable.Lower
import Cohesive.Relations.Plan

/-! Serialize the typed logical plan. A query document contains definitions only.
Snapshot rows, partition and arguments arrive with each invocation. -/
namespace Cohesive.Catalog
open Lean (Json toJson)
open Portable.Wire

private def node (tag : String) (children : Array Json) :=
  Json.mkObj [(tag, .arr children)]

-- Preserve field boundaries even when a portable label contains a dot.
private def segments : Path s k → List String
  | .here (name := n) => [n]
  | .next p => segments p
  | .down p q => segments p ++ segments q

-- Whole nested records can be selected by queries. Scalar terms share the
-- same checked IR and encoding as transitions and workflow predicates.
private def expr : {k : Contract} → Expr s c k → Lower Json
  | .scalar _, e => do
    let term ← Portable.IR.Expression.lower
      (fun p => pure (Portable.IR.Selection.left (segments p)))
      (fun p => pure (Portable.IR.Selection.right (segments p))) Portable.IR.useEnum e
    return expression (selection toJson) term
  | _, .left p => pure (selection toJson (.left (segments p)))
  | _, .right p => pure (selection toJson (.right (segments p)))
  | _, _ => throw "unsupported object expression"

private def projection (lower : ∀ {k}, f k → Lower Json) :
    Projection f s → Lower (List (String × Json))
  | .nil => pure []
  | .cons (name := n) v rest => do return (n, ← lower v) :: (← projection lower rest)

private def key : KeyField r a k → Lower Json
  | .scalar e => expr e

private def measure : Measure r a g k → Lower Json
  | .keyField path => pure (Json.mkObj [("key", toJson (segments path))])
  | .count => pure (.str "count")
  | .countDistinct e => do return Json.mkObj [("countDistinct", ← expr e)]
  | .sum e => do return Json.mkObj [("sum", ← expr e)]
  | .min e => do return Json.mkObj [("min", ← expr e)]
  | .max e => do return Json.mkObj [("max", ← expr e)]
  | .avgFloor e => do return Json.mkObj [("avgFloor", ← expr e)]
  | .any e => do return Json.mkObj [("any", ← expr e)]
  | .all e => do return Json.mkObj [("all", ← expr e)]
  | .filter p m => do return node "filter" #[← expr p, ← measure m]

private def observation : Observe s k → String
  | .scalar => "scalar"
  | .collect => "collect"
  | .existsRow => "exists"

-- Nested output types are derived again at admission. They are never legal
-- selectors for unchecked scalar equality or direct optional dereference.
private def resultFields : Shape → Lower (List (String × Json))
  | .nil => pure []
  | .field name k rest => do
    let kind ← match k with
      | .scalar kind => scalarKind kind
      | .object child => do pure (Json.mkObj [("object", toJson (← resultFields child))])
      | .collection child => do pure (Json.mkObj [("collection", toJson (← resultFields child))])
      | .optional child => do pure (Json.mkObj [("optional", toJson (← resultFields child))])
    return (name, kind) :: (← resultFields rest)

private def tree : Plan db a r → Lower Json
  | .scan root _ => pure (Json.mkObj [("scan", toJson (⟨root.id, root.revision⟩ : Portable.IR.Ref))])
  | .filter input pred => do return node "filter" #[← tree input, ← expr pred]
  | .project input cols => do return node "project" #[← tree input, toJson (← projection expr cols)]
  | .leftJoin name left right pred required matched _ => do
    return node "leftJoin" #[.str name, ← tree left, ← tree right, ← expr pred,
      toJson (← projection expr required), toJson (← projection expr matched)]
  | .group input keys measures => do
    return node "group" #[← tree input, toJson (← projection key keys),
      toJson (← projection measure measures)]
  | .bind (b := childParams) name outer child args mode _ => do
    return node "bind" #[.str name, ← tree outer, ← tree child, toJson (← Portable.Wire.fields false childParams),
      toJson (← projection expr args), .str (observation mode)]

/-- Derive a standalone query model with exact sources and ordered input and
result contracts. This profile admits flat scalar inputs and nested results. -/
def Plan.lowerQuery {db : Catalog} (q : Plan db a r) (id : String) (revision : Nat)
    (source : String) : Except String Json := do
  if id.isEmpty || revision == 0 || revision >= 2^53 || source.isEmpty then
    throw "expected a named query, positive revision and source location"
  let build : Lower Json := do
    let entities ← db.entries.mapM fun ⟨s, root⟩ => do
      unless s.fields.isEmpty do throw s!"{root.id}: query source refinements unsupported"
      entitySpec (← Portable.IR.entityContract root)
    return Json.mkObj [
      ("query", toJson (⟨id, revision⟩ : Portable.IR.Ref)), ("source", .str source),
      ("requires", toJson ["catalog-query", "ordered-bags", "checked-i64"]),
      ("entities", toJson entities), ("params", toJson (← Portable.Wire.fields false a)),
      ("result", toJson (← resultFields r)), ("plan", ← tree q)]
  let (model, enums) ← (build.run {}).mapError fun err => s!"{source}: {id}: {err}"
  return model.setObjVal! "enums" (enumCatalog enums)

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
