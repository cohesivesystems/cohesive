import Cohesive.Portable.EntityLower
import Cohesive.Portable.TransitionWire

/-!
# Entity storage

A logical address always includes scope and local ID. A storage partition
selects where to find that address. Derive its components from typed paths,
then ask whether a point lookup can reproduce them without loading a row.
The deployment adapter decides which of the resulting routes it can execute.
-/
namespace Cohesive.Storage
open Portable

/-- Nonempty physical key expression. Component boundaries survive composition. -/
inductive Partition (s : Shape) where
  /-- Constant provider key, independent of the logical scope check. -/
  | fixed (value : String)
  /-- A required text field on this particular row schema. -/
  | field (path : Path s text)
  /-- Concatenate components in order without delimiter encoding. -/
  | pair (left right : Partition s)

/-- One component obtainable before fetching state. -/
inductive Component where
  /-- Trusted logical partition. -/
  | scope
  /-- Entity-local identifier. -/
  | identity
  /-- Literal provider key. -/
  | fixed : String → Component
  deriving BEq, Lean.ToJson, Repr

/-- Routing failures precede adapter selection and any external access. -/
inductive RoutingError where
  /-- A read by entity key lacks this input. Preserve nested field boundaries. -/
  | pointNeedsField (path : List String)
  /-- The requested key or observation belongs to another logical partition. -/
  | outsideScope
  /-- The storage profile cannot address this scope or opaque ID. -/
  | invalidKey
  /-- Empty physical partition components are unsupported. -/
  | emptyComponent
  deriving BEq, Lean.ToJson, Repr

/-- Resolve a write with its observation, or a point plan with no observation.
The two selectors of an entity always use the logical key. A different path
can supply a write component but cannot bootstrap a point read. -/
def Partition.resolve (entity : Entity s) (row : Option (Record s.shape)) :
    Partition s.shape → Except RoutingError (List Component)
  | .fixed value => if value.isEmpty then .error .emptyComponent else .ok [.fixed value]
  | .field p =>
    if p.directName == entity.partition.directName then .ok [.scope]
    else if p.directName == entity.identity.directName then .ok [.identity]
    else match row with
      | none => .error (.pointNeedsField p.segments)
      | some r =>
        let value := p.read r
        if value.isEmpty then .error .emptyComponent else .ok [.fixed value]
  | .pair a b => do return (← a.resolve entity row) ++ (← b.resolve entity row)

/-- Every successful point plan is independent of all non-key row data. -/
theorem Partition.stable (entity : Entity s) (p : Partition s.shape) (row : Record s.shape)
    (h : p.resolve entity none = .ok parts) : p.resolve entity (some row) = .ok parts := by
  induction p generalizing parts with
  | fixed => exact h
  | field =>
    simp only [resolve] at h ⊢
    split at h <;> simp_all
    split at h <;> simp_all
  | pair a b ha hb =>
    simp only [resolve, bind, Except.bind] at h ⊢
    cases ea : a.resolve entity none <;> simp only [ea] at h
    · contradiction
    cases eb : b.resolve entity none <;> simp only [eb] at h
    · contradiction
    rwa [ha ea, hb eb]

private def address (scope : String) (key : EntityKey entity)
    (route : Except RoutingError (List Component)) : Except RoutingError (List String) := do
  unless key.partition == scope do throw .outsideScope
  unless Get.validPartition scope && !key.id.trimAscii.isEmpty && !key.id.contains '\x00' do throw .invalidKey
  return (← route).map fun
    | .scope => key.partition
    | .identity => key.id
    | .fixed value => value

/-- Route a point lookup using just the exact key in the authorized scope. -/
def Partition.point (p : Partition s.shape) (scope : String) {entity : Entity s}
    (key : EntityKey entity) : Except RoutingError (List String) :=
  address scope key (p.resolve entity none)

/-- Route an observation, retaining the scope check even for fixed physical keys. -/
def Partition.write (p : Partition s.shape) (scope : String) (entity : Entity s)
    (row : Record s.shape) : Except RoutingError (List String) :=
  address scope (entity.key row) (p.resolve entity (some row))

/-- Point reads and writes of the same address agree, including scope rejection. -/
theorem Partition.agree (entity : Entity s) (p : Partition s.shape) (scope : String)
    (row : Record s.shape) (h : p.resolve entity none = .ok parts) :
    p.write scope entity row = p.point scope (entity.key row) := by
  simp only [write, point, p.stable entity row h, h]

/-- Preserve the source contract until it can be compared with the application. -/
structure Binding where
  /-- Schema index shared by the owner and its partition expression. -/
  {schema : Schema}
  /-- The entity served by both point and query paths. -/
  entity : Entity schema
  /-- One named resource in the deployment. -/
  resource : String
  /-- Physical selector for this entity. -/
  partitionBy : Partition schema.shape
  /-- Exact queries allowed to observe this authority independently. -/
  independent : List IR.Ref := []

/-- Exact subject, independent of how the schema was authored. -/
def Binding.subject (b : Binding) : IR.Ref := ⟨b.entity.id, b.entity.revision⟩

/-- Where an effective resource choice came from. -/
inductive Origin where
  /-- Inherit the default authority and scope selector. -/
  | inherited
  /-- A binding named this owner explicitly. -/
  | declared
  deriving BEq, Lean.ToJson

/-- Effective placement in application order, before adapter-specific encoding. -/
structure Decision where
  /-- Exact owner of the stored observations. -/
  subject : IR.Ref
  /-- Authority for point operations and scans. -/
  resource : String
  /-- Scope checked even if the physical route is a literal. -/
  scope : String
  /-- Ordered components derivable on both read and write. -/
  components : List Component
  /-- Whether the application used the deployment default for this root. -/
  origin : Origin
  /-- Query consent retained until the linker can verify the actual scans. -/
  independent : List IR.Ref
  deriving BEq, Lean.ToJson

/-- Failures with enough context to identify the declaration to change. -/
inductive Error where
  /-- No declared application entity has this exact identity. -/
  | unknownSubject (subject : IR.Ref)
  /-- The same root was assigned more than once. -/
  | duplicateBinding (subject : IR.Ref)
  /-- Two application modules claim the same owner, even across revisions. -/
  | duplicateRoot (name : String)
  /-- A module without declared identity cannot be stored by this profile. -/
  | externalRoot (name : String)
  /-- The source contract could not be lowered. -/
  | invalidContract (subject : IR.Ref) (reason : String)
  /-- Selectors, field contracts or ordered schema differ under the same revision. -/
  | conflictingContract (subject : IR.Ref)
  /-- The point route could not be derived. -/
  | routing (subject : IR.Ref) (resource : String) (reason : RoutingError)
  /-- Resource selection must be unambiguous before checking adapter capabilities. -/
  | invalidResources
  /-- A declared authority is absent from this deployment. -/
  | missingResource (subject : IR.Ref) (resource : String)
  /-- The adapter cannot implement the entire selected route. -/
  | unsupportedPartition (decision : Decision)
  /-- The conditional item protocol requires exactly one owner. -/
  | itemOwners (resource : String) (subjects : List IR.Ref)
  /-- Check the item database, container, row bound and byte limit. -/
  | invalidItem (resource : String)
  /-- A local query does not need permission to read an independent authority. -/
  | unexpectedConsent (subject : IR.Ref)
  deriving BEq, Lean.ToJson

private def contract (entity : Entity s) : Except Error IR.EntityContract := do
  let (c, _) ← ((IR.entityContract entity).run {}).mapError
    (.invalidContract ⟨entity.id, entity.revision⟩ ·)
  return c

/-- Resolve defaults and explicit owners once. Compare lowered contracts before
erasing the typed selectors. Never silently fall back on an unmatched binding. -/
def plan (app : Application) (bindings : List Binding) (fallback : String) :
    Except Error (List Decision) := do
  let mut decisions : Array Decision := #[]
  for m in app.entities do
    let .declared entity _ := m.root | throw (.externalRoot m.root.id)
    let subject : IR.Ref := ⟨entity.id, entity.revision⟩
    if decisions.any (·.subject.id == entity.id) then throw (.duplicateRoot entity.id)
    match bindings.filter (·.subject == subject) with
    | [] => decisions := decisions.push ⟨subject, fallback, app.partition, [.scope], .inherited, []⟩
    | [b] =>
      unless (← contract entity) == (← contract b.entity) do throw (.conflictingContract subject)
      let parts ← (b.partitionBy.resolve b.entity none).mapError (.routing subject b.resource ·)
      decisions := decisions.push ⟨subject, b.resource, app.partition, parts, .declared, b.independent⟩
    | _ => throw (.duplicateBinding subject)
  for b in bindings do
    unless decisions.any (·.subject == b.subject) do throw (.unknownSubject b.subject)
  return decisions.toList

/-- Override one input column. Unmentioned fields use their own names.
The logical partition always comes from the application. -/
inductive Mapping (s : Shape) where
  /-- Read a required member under a different name. -/
  | fromKey {k : Contract} (path : Path s k) (key : String)
  /-- Supply a typed scalar that input rows cannot override. -/
  | set {k : Scalar} (path : Path s (.scalar k)) (value : k.Val)

/-- One named array in a fresh-store import, retaining the exact target schema. -/
structure Import where
  /-- Index shared by the target and all overrides. -/
  {schema : Schema}
  /-- Top-level JSON member. -/
  collection : String
  /-- Root to initialize, independent of any public operation. -/
  entity : Entity schema
  /-- Typed overrides for the same-name convention. -/
  mappings : List (Mapping schema.shape)

/-- Declare one required collection, including when its initial contents are empty. -/
def seedFrom (collection : String) (entity : Entity s)
    (mappings : List (Mapping s.shape) := []) : Import :=
  { collection, entity, mappings }

/-- A resolved input for one non-scope column. -/
inductive ImportSource where
  /-- Exact member of the input row. -/
  | field : String → ImportSource
  /-- Deployment-owned scalar, encoded using the entity wire representation. -/
  | constant : Wire.Literal → ImportSource
  deriving Lean.ToJson

/-- Portable complete mapping in entity field order, excluding trusted scope. -/
structure ImportPlan where
  /-- Required JSON array. -/
  collection : String
  /-- Exact root and revision. -/
  subject : IR.Ref
  /-- Target field and the sole source for its value. -/
  fields : List (String × ImportSource)
  deriving Lean.ToJson

private def Import.lower (i : Import) : Except String ImportPlan := do
  let some scope := i.entity.partition.directName | throw "expected direct partition"
  let targets := i.schema.shape.names.erase scope
  let mut overrides : List (String × ImportSource) := []
  for mapping in i.mappings do
    let (name, source) ← match mapping with
      | .fromKey path key => pure (path.directName, ImportSource.field key)
      | .set (k := k) path value => do
        if path.directName == i.entity.identity.directName then throw "import requires input identity"
        let lit : Wire.Literal := ⟨k, value⟩
        if let ⟨.integer, n⟩ := lit then
          unless -(2^63) ≤ n ∧ n < 2^63 do throw "import constant exceeds i64"
        pure (path.directName, ImportSource.constant lit)
    let some target := name | throw "expected direct import field"
    unless targets.contains target && !(overrides.lookup target).isSome do
      throw s!"{i.collection}: reserved or duplicate target '{target}'"
    overrides := (target, source) :: overrides
  let fields := targets.map fun t => (t, (overrides.lookup t).getD (.field t))
  let mut keys : List String := []
  for (_, source) in fields do
    if let .field key := source then
      if key.isEmpty || key == scope || keys.contains key then
        throw s!"{i.collection}: invalid or duplicate input '{key}'"
      keys := key :: keys
  return ⟨i.collection, ⟨i.entity.id, i.entity.revision⟩, fields⟩

/-- An import is optional. When enabled, require a bijection between named
collections and declared roots so omitted data cannot mean an empty store. -/
def planImports (app : Application) (imports : List Import) : Except String (List ImportPlan) := do
  if imports.isEmpty then return []
  unless imports.length == app.entities.length do throw "expected one import per entity"
  let mut plans : Array ImportPlan := #[]
  for m in app.entities do
    let .declared entity refs := m.root | throw "expected declared import root"
    for ref in refs do
      unless imports.any (fun entry =>
          entry.entity.id == ref.target.id && entry.entity.revision == ref.target.revision) do
        throw s!"{entity.id}: missing import target '{ref.target.id}'"
    let [i] := imports.filter (·.entity.id == entity.id)
      | throw s!"{entity.id}: missing or duplicate import"
    if i.collection.isEmpty || plans.any (·.collection == i.collection) then
      throw s!"{entity.id}: empty or duplicate import collection"
    let expected ← (contract entity).mapError (fun e => (Lean.toJson e).compress)
    let actual ← (contract i.entity).mapError (fun e => (Lean.toJson e).compress)
    unless expected == actual do
      throw s!"{i.collection}: conflicting import contract"
    plans := plans.push (← i.lower)
  return plans.toList

end Cohesive.Storage
