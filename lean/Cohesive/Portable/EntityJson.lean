import Cohesive.Portable.EntityLower
import Cohesive.Portable.TransitionJson

/-!
# Entity and schema JSON projection

The current reader uses a sorted, deduplicated catalog per root. Reference
edges carry exact revisions. Row keys, seeds and creation templates retain
the layout expected by the Rust interpreter.
-/
namespace Cohesive.Portable.Wire
open Lean (Json toJson)

private def references (s : IR.SchemaDefinition) :=
  s.fields.map fun f => (f.name, f.spec.id)

/-- Emit one definition per refinement ID and ordered field uses per schema. -/
def refinements (s c : IR.SchemaDefinition) : Except String Json := do
  let specs ← s.register {} >>= c.register
  let catalog : Refinements := ⟨specs.toList.map Prod.snd, references s, references c⟩
  return toJson catalog

/-- Project the exact selectors and row layout of a declared entity.
Root constraints are carried separately with each command. -/
def entitySpec (e : IR.EntityContract) : Lower Entity := do
  let .declared target identity partition := e.subject | throw "expected declared entity"
  return ⟨target.id, target.revision, ← fields false e.schema.shape, identity, partition⟩

private def domain (d : IR.EntityDefinition) : Lower Json := do
  let entities ← ofExcept (d.register {})
  let specs ← entities.toList.mapM fun (_, e) => entitySpec e
  let links ← d.references.mapM fun r => do
    let .declared target .. := r.target.subject | throw "expected declared reference target"
    return (⟨r.field, target.id, target.revision⟩ : Reference)
  return toJson (Domain.mk specs links)

/-- Bind projected columns against the exact source revision. -/
def readDefinition (q : IR.ReadDefinition) : Except String Json := do
  let .declared root .. := q.owner.subject | throw "expected declared point read target"
  return toJson (Read.mk q.target.id q.target.revision root.id root.revision q.columns)

/-- Encode the creation contract with its vacant identity slot intact. -/
def initializerJson (c : IR.Initializer) : Json :=
  toJson (c.target, encode c.owner.schema.shape c.initial)

/-- Attach storage requirements only when projecting a local deployment. -/
def entityState (d : IR.EntityDefinition) (repository : Repository) : Lower (List (String × Json)) := do
  let state ← match d.root.subject with
    | .external _ => do pure ("state", toJson (← fields false d.root.schema.shape))
    | .declared .. => do pure ("domain", ← domain d)
  let capability := match repository with
    | .atomicEntity => "atomicEntity"
    | .durableAtomicEntity => "durableAtomicEntity"
  return [("entity", Json.str d.root.id), ("repository", .str capability),
    state, ("invariant", invariant d.invariant),
    ("seeds", toJson (d.seeds.map fun (id, x) => (id, encode d.root.schema.shape x)))]

end Cohesive.Portable.Wire
