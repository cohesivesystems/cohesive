import Cohesive.Portable.Link
import Cohesive.Portable.Query

/-! A complete result for one typed query input. Enumeration, capture, placement and
public read routes are independent of the computation. -/
namespace Cohesive.Portable

/-- Preserve the query's parameter and result types until lowering. -/
inductive KeyedMaterialization where
  /-- Keep every row in the relation, including duplicates and the empty result. -/
  | rows {db : Catalog} {params : Shape} {result : Shape}
      (id : String) (revision : Nat) (query : CatalogQuery db params result)
      (limits : ViewLimits := {})
  /-- Project a collection from a single root, optionally taking an ordered prefix. -/
  | ordered {db : Catalog} {params : Shape} {result : Shape}
      {query : CatalogQuery db params result}
      (id : String) (revision : Nat) (projection : OrderedView query) (limits : ViewLimits := {})

/-- The result contract. Row budgets reject overflow without truncating the relation. -/
inductive IR.KeyedResult where
  /-- Keep the complete relation within the supplied row and byte budgets. -/
  | rows : Nat → Nat → KeyedResult
  /-- Apply the shared ordered projection and its own inclusive budgets. -/
  | ordered : IR.Application.ViewPolicy → KeyedResult
  deriving Lean.ToJson

/-- A named, versioned computation over one registered relational operation. -/
structure IR.KeyedPlan where
  /-- Logical result identity. -/
  target : IR.Ref
  /-- Exact query identity, resolved against the accompanying definition. -/
  query : IR.Ref
  /-- How each input's complete result is constructed. -/
  result : IR.KeyedResult
  deriving Lean.ToJson

/-- The query's parameter schema is the only key schema. No implicit casts. -/
def IR.Query.Document.keyLayout (doc : IR.Query.Document) : Except String Wire.Layout := do
  let (fields, _) ← (Wire.fields false doc.definition.params).run {}
  if fields.isEmpty || !fields.all (fun (_, k) => k matches .text | .integer | .flag | .enum _) then
    throw "expected a nonempty key of scalar query parameters"
  return fields

/-- Resolve a declaration independently of all application and adapter settings. -/
def KeyedMaterialization.lower (m : KeyedMaterialization) :
    Except String (IR.KeyedPlan × IR.Query.Document) := do
  let prepare := fun (id : String) (revision : Nat) (limits : ViewLimits) => do
    if id.trimAscii.isEmpty || id.contains '\x00' || revision == 0 || revision >= 2^53 then
      throw "expected a named materialization with a positive safe revision"
    ViewLimits.framework.overlay limits (.materialization id)
  match m with
  | .rows id rev query settings =>
    let limits ← prepare id rev settings
    let doc ← query.lower
    discard doc.keyLayout
    return (⟨⟨id, rev⟩, doc.target, .rows limits.maxRows.value limits.maxBytes.value⟩, doc)
  | .ordered id rev view settings =>
    let policy ← view.lowerPolicy id (← prepare id rev settings)
    let doc ← view.query.lower
    discard doc.keyLayout
    return (⟨⟨id, rev⟩, doc.target, .ordered policy⟩, doc)

end Cohesive.Portable
