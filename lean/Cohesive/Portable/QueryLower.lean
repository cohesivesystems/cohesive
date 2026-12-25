import Cohesive.Portable.QueryIR
import Cohesive.Portable.EntityLower

/-!
# Resolve a relational query without choosing a codec

Typed source slots prove exact membership. Resolve expressions in their
original scopes before replacing paths with segment lists. Validate every
intermediate layout, including columns later hidden by another projection.
-/
namespace Cohesive.Portable.IR.Query

private def term (e : Expr l r (.scalar k)) : Lower (Term k) :=
  Expression.paths useEnum e

private def nested : Expr l r k → Lower Field
  | .left p => pure (.left p.segments)
  | .right p => pure (.right p.segments)
  | _ => throw "unsupported object expression"

private def column : {k : Contract} → Expr l r k → Lower (Column k)
  | .scalar _, e => term e
  | .object _, e | .nullable _, e | .optional _, e | .collection _, e => nested e

private def projection (lower : ∀ {k}, f k → Lower (g k)) :
    Projection f s → Lower (Projection g s)
  | .nil => pure .nil
  | .cons (name := name) v rest => do
    let field ← try lower v catch err => throw s!"{name}: {err}"
    return .cons field (← projection lower rest)

private def key : Catalog.KeyField r a k → Lower (Key k)
  | .scalar e => Key.scalar <$> term e

private def measure : Catalog.Measure r a g k → Lower (Measure k)
  | .keyField path => pure (.keyField path.segments)
  | .count => pure .count
  | .countDistinct e => return .countDistinct (← term e)
  | .sum e => return .sum (← term e)
  | .min e => return .min (← term e)
  | .max e => return .max (← term e)
  | .avgFloor e => return .avgFloor (← term e)
  | .any e => return .any (← term e)
  | .all e => return .all (← term e)
  | .filter p m => return .filter (← term p) (← measure m)

private def tree : Catalog.Plan db a r → Lower (Node a r)
  | .scan root _ => pure (.scan ⟨root.id, root.revision⟩)
  | .sumOver name input value byKey order _ => do
    if name.isEmpty then throw "empty window label"
    match Catalog.checkWindow byKey order with
    | .error err => throw err
    | .ok _ => pure ()
    return .sumOver name (← tree input) value.segments (Catalog.orderColumns byKey) (Catalog.orderColumns order)
  | .join (out := out) left right test matched fallback => do
    checkNames out
    return .join (← tree left) (← tree right) (← term test) (← projection column matched)
      (← fallback.mapM (projection column))
  | .page input p => do
    let spec ← match p.resolve with
      | .ok spec => pure spec
      | .error reason => throw reason
    return .page (← tree input) spec
  | .filter input pred => return .filter (← tree input) (← term pred)
  | .project (out := out) input cols => do
    checkNames out
    return .project (← tree input) (← projection column cols)
  | .leftJoin (fields := fields) (item := item) name left right pred required matched _ => do
    checkNames (.field name (.optional item) fields)
    return .leftJoin name (← tree left) (← tree right) (← term pred)
      (← projection column required) (← projection column matched)
  | .group (g := keysShape) (out := out) input keys measures => do
    checkNames keysShape
    checkNames out
    return .group (← tree input) (← projection key keys) (← projection measure measures)
  | .bind (b := childParams) name outer child args mode _ => do
    -- Freshness is proved by Plan.bind. Child parameters are an independent
    -- invocation boundary even when the output drops the entire child.
    if name.isEmpty then throw "empty subquery binding"
    admit false childParams
    return .bind name (← tree outer) (← tree child) (← projection column args) mode

/-- Collect the complete snapshot contract, including unused slots. Reject
refined sources until both the portable reader and adapters can enforce them. -/
def lower {db : Catalog} (q : Catalog.Plan db params result) (id : String)
    (revision : Nat) (source : String) : Except String Document := do
  if id.isEmpty || revision == 0 || revision >= 2^53 || source.isEmpty then
    throw "expected a named query, positive revision and source location"
  let build : Lower (List EntityContract × Node params result) := do
    let sources ← db.entries.mapM fun ⟨s, root⟩ => do
      unless s.fields.isEmpty do throw s!"{root.id}: query source refinements unsupported"
      entityContract root
    admit false params
    return (sources, ← tree q)
  let ((sources, plan), enums) ← (build.run {}).mapError fun err => s!"{source}: {id}: {err}"
  return ⟨⟨id, revision⟩, source, ⟨sources, params, result, plan, enums⟩⟩

end Cohesive.Portable.IR.Query

/-- Inspect an executable relational definition without JSON or a target adapter. -/
def Cohesive.Portable.CatalogQuery.lower (q : Cohesive.Portable.CatalogQuery db params result) :
    Except String Cohesive.Portable.IR.Query.Document :=
  Cohesive.Portable.IR.Query.lower q.plan q.id q.revision q.source
