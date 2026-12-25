import Cohesive.Portable.EntityLower
import Cohesive.Portable.TransitionJson

/-!
# Entity and schema wire projection

The current reader uses a sorted, deduplicated catalog per root. Reference
edges carry exact revisions. Row keys, seeds and creation templates retain
the layout expected by the Rust interpreter.
-/
namespace Cohesive.Portable.Wire

private def references (s : IR.SchemaDefinition) :=
  s.fields.map fun f => (f.name, f.spec.id)

/-- Emit one definition per refinement ID and ordered field uses per schema. -/
def refinements (s c : IR.SchemaDefinition) : Except String Refinements := do
  let specs ← s.register {} >>= c.register
  return ⟨specs.toList.map Prod.snd, references s, references c⟩

/-- Project the exact selectors and row layout of a declared entity.
Root constraints are carried separately with each command. -/
def entitySpec (e : IR.EntityContract) : Lower Entity := do
  let .declared target identity partition := e.subject | throw "expected declared entity"
  return ⟨target.id, target.revision, ← fields false e.schema.shape, identity, partition⟩

private def domain (d : IR.EntityDefinition) : Lower Domain := do
  let entities ← ofExcept (d.register {})
  let specs ← entities.toList.mapM fun (_, e) => entitySpec e
  let links ← d.references.mapM fun r => do
    let .declared target .. := r.target.subject | throw "expected declared reference target"
    return (⟨r.field, target.id, target.revision⟩ : Reference)
  return ⟨specs, links⟩

/-- Bind projected columns against the exact source revision. -/
def readDefinition (q : IR.ReadDefinition) : Except String Read := do
  let .declared root .. := q.owner.subject | throw "expected declared point read target"
  let values := scalarColumns .entity q.columns
  -- Preserve existing pins when a query only renames source fields.
  let direct := values.filterMap fun
    | (name, .entity field) => some (name, field)
    | _ => none
  let compact := direct.length == values.length
  return ⟨q.target.id, q.target.revision, root.id, root.revision,
    if compact then direct else [], if compact then none else some values⟩

/-- Encode the creation contract with its vacant identity slot intact. -/
def initializer (c : IR.Initializer) : IR.Ref × RowValue :=
  (c.target, ⟨c.owner.schema.shape, c.initial⟩)

/-- Attach storage requirements only when projecting a local deployment. -/
def entityState (d : IR.EntityDefinition) (repository : Repository) : Lower SharedState := do
  let (state, catalog) ← match d.root.subject with
    | .external _ => do pure (some (← fields false d.root.schema.shape), none)
    | .declared .. => do pure (none, some (← domain d))
  return {
    entity := d.root.id, repository, state? := state, domain? := catalog
    invariant := expression Expr.entity d.invariant
    seeds := d.seeds.map fun (id, x) => (id, ⟨d.root.schema.shape, x⟩) }

end Cohesive.Portable.Wire
