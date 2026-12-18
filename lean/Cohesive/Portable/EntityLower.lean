import Std.Data.HashSet
import Cohesive.Portable.TransitionLower

/-!
# Resolve entity contracts before linking or encoding

Definition links are exact. An entity reference projects an address, so
target declarations need not be hosted by this application. Initializers
remain typed rows until the selected transport writes them.
-/
namespace Cohesive.Portable
namespace IR

/-- Resolve a shared declared entity without assuming any module or repository. -/
def entityContract (root : Entity s) : Lower EntityContract := do
  return ⟨← subjectOf (.declared root), ← schemaDefinition s⟩

private def columns : {t : Shape} → Project s .nil t → Lower (Projection (ScalarColumn String) t)
  | .nil, .nil => pure .nil
  | .field _ (.scalar _) _, .cons x xs => do
    if (Arithmetic.expression x).isSome then throw "point query arithmetic requires range evidence"
    let e ← Expression.lower (fun p => direct p)
      (fun _ => throw "no command in a point query") useEnum x
    return .cons (.scalar e) (← columns xs)
  | _, _ => throw "point queries require scalar fields"

/-- Resolve output selectors once while retaining the exact source and result. -/
def PointRead.definition {root : Entity s} (q : PointRead root) : Lower ReadDefinition := do
  return ⟨⟨q.id, q.revision⟩, ← entityContract root, q.result, ← columns q.project⟩

private def selectsIdentity (key identity : String) :
    {s : Shape} → Projection (ScalarColumn String) s → Bool
  | .nil, .nil => false
  | .field label _ _, .cons (.scalar e) xs =>
    if label == key then e == .field identity else selectsIdentity key identity xs

/-- Resolve a materialization from either a typed endpoint or a store binding.
A computed key would need impact analysis for moves and collisions. -/
def Materialization.lower (m : Storage.Materialization) : Except String Materialization := do
  if let .asynchronous (.bounded ms) := m.maintenance then
    unless 0 < ms && ms ≤ 2147483647 do
      throw "materialization lag must be between 1 and 2147483647 milliseconds"
  let (q, _) ← m.projection.definition.run {}
  let some key := m.key.directName | throw "expected a direct materialization key"
  let .declared _ identity _ := q.owner.subject | throw "expected declared materialization source"
  unless selectsIdentity key identity q.columns do
    throw "materialization key must select the source identity"
  return ⟨q, key, m.maintenance⟩

private def checkRow : (s : Shape) → Record s → Except String Unit
  | .nil, _ => pure ()
  | .field _ (.scalar .integer) rest, r => checkInteger r.1 *> checkRow rest r.2
  | .field _ _ rest, r => checkRow rest r.2

/-- Preserve a typed initial observation. The declaration proves the ID is
vacant. Only module admission knows its partition, links and state invariant. -/
def Create.definition {root : Entity s} (c : Create root) : Lower Initializer := do
  let subject ← subjectOf (.declared root)
  let fields ← checkedFields s
  ofExcept (checkRow s.shape c.initial)
  return ⟨⟨c.id, c.revision⟩, ⟨subject, ⟨s.shape, fields⟩⟩, c.initial⟩

private def links : Binding s → Lower (List EntityReference)
  | .external _ => pure []
  | .declared _ refs => do
    let mut result : Std.TreeMap String EntityReference := {}
    for r in refs do
      let name ← direct r.field
      if result.contains name then throw s!"duplicate reference on '{name}'"
      unless r.targetSchema.fields.isEmpty do
        throw s!"{r.target.id}: refinements on reference targets are unsupported"
      result := result.insert name ⟨name, ← entityContract r.target⟩
    return result.toList.map Prod.snd

-- A reference can use the identity slot itself. Its empty value is legal
-- only until the host supplies a fresh ID when realizing a creation template.
private def validLinks {root : Entity s} (refs : List (Reference root)) (row : Record s.shape) : Bool :=
  refs.all fun r => r.field.directName == root.identity.directName || Get.validPartition (r.field.read row)

private def seedPartition (row : Record s.shape) : Binding s → Lower String
  | .external _ => pure ""
  | .declared root refs => do
    let key := root.key row
    unless Get.validPartition key.partition && validLinks refs row do
      throw s!"seed '{key.id}': invalid entity key or reference"
    return key.partition

/-- Check seeds by full partition and local ID, and collect the direct
reference closure. This is shared by standalone and application export. -/
def entityState {s : Schema} (root : Binding s) (inv : Expr s.shape .nil flag)
    (seeds : List root.Seed) : Lower EntityDefinition := do
  let subject ← subjectOf root
  let fields ← checkedFields s
  let references ← links root
  let invariant ← Transition.invariant inv
  let rows := seeds.map root.seed
  let mut seen : Std.HashSet (String × String) := {}
  for (id, row) in rows do
    let partition ← seedPartition (s := s) row root
    if !Get.validPartition id || seen.contains (partition, id) then
      throw s!"{root.id}: invalid or duplicate seed '{id}'"
    seen := seen.insert (partition, id)
    ofExcept (checkRow s.shape row)
    unless safeObservation s inv row do throw s!"{root.id}: initial invariant failed for {id}"
  let d : EntityDefinition := {
    root := ⟨subject, ⟨s.shape, fields⟩⟩
    references, invariant, seeds := rows }
  let _ ← ofExcept (d.register {})
  return d

private def read : (b : Binding s) → b.Query → Lower ReadDefinition
  | .declared .., q => q.definition
  | .external _, q => nomatch q

private def creation (partition : String) (inv : Expr s.shape .nil flag) :
    (b : Binding s) → b.Create → Lower Initializer
  | .external _, c => nomatch c
  | .declared root refs, c => do
    unless root.partition.read c.initial == partition && safeObservation s inv c.initial do
      throw s!"{c.id}: unsafe or out-of-scope initializer"
    unless validLinks refs c.initial do throw s!"{c.id}: invalid initializer reference"
    c.definition

end IR

/-- Resolve entity-owned declarations and collect dependencies for every
command on this root, including enums used only in the invariant. -/
def EntityModule.lowerState (group : EntityModule) (partition : String) : IR.Lower IR.EntityDefinition := do
  unless Get.validPartition partition do throw s!"invalid application partition '{partition}'"
  let d ← IR.entityState group.root group.invariant group.seeds
  let queries ← group.queries.mapM (IR.read group.root)
  let creates ← group.creates.mapM (IR.creation partition group.invariant group.root)
  return { d with queries, creates }

/-- Inspect a module's typed state, direct reference contracts, point reads
and creation templates. The application supplies its trusted local partition.
Transition verification remains a separate publication step. -/
def EntityModule.lower (group : EntityModule) (partition : String) : Except String IR.EntityDefinition := do
  return (← (group.lowerState partition).run {}).1

end Cohesive.Portable
