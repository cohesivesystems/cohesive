import Cohesive.Portable.Link
import Cohesive.Syntax.Expression
import Cohesive.Portable.EntityLower
import Cohesive.Portable.TransitionJson
import Cohesive.Relations.MultiEnrichment

/-!
# Entity storage

A logical address always includes scope and local ID. A storage partition
selects where to find that address. Derive its components from typed paths,
then ask whether a point lookup can reproduce them without loading a row.
The deployment adapter decides which of the resulting routes it can execute.
-/
namespace Cohesive.Storage
open Portable
open scoped Cohesive.ExpressionSyntax

/-- Narrow a stream to one producer. Membership is checked at authoring time
and the exact producer and event contract are checked again at deployment. -/
def eventsFrom (event : EventContract) (op : Command root cmd (.named contracts) outcome)
    (_ : event ∈ contracts := by decide) : Stream :=
  .published event (some ⟨op.id, op.revision⟩)

section
open Lean
private def eventsKeyword := Parser.nonReservedSymbol "events" (includeIdent := true)

/-- Subscribe to every producer of a named event contract. -/
scoped macro:lead eventsKeyword event:term:max : term => `(Stream.events $event)
/-- Subscribe to the named event from one checked producer. -/
scoped syntax:lead atomic(eventsKeyword ident "from") ident : term
macro_rules
  | `(events $event:ident from $op:ident) => `(eventsFrom $event $op)

private def changesKeyword := Parser.nonReservedSymbol "changes" (includeIdent := true)

/-- Select before/after fields with lexical binders and no callback in the IR. -/
scoped syntax:lead atomic(changesKeyword str num ident "fun") ident ident "=>" "{"
    "where" ident "!=" ident "select" "{" (ident ":=" ident),+ "}" "}" : term

macro_rules
  | `(changes $id:str $rev:num $entity:ident fun $old:ident $new:ident => {
      where $left:ident != $right:ident select { $[$labels:ident := $fields:ident],* } }) => do
    if old.getId == new.getId then Macro.throwErrorAt new "expected distinct image binders"
    let a ← ExpressionSyntax.scopedPath old left
    let b ← ExpressionSyntax.scopedPath new right
    unless a.getId == b.getId do Macro.throwErrorAt right "expected the same field on both images"
    Schema.checkFieldNames labels
    let mut cols := #[]
    for label in labels, field in fields do
      let (binder, path) ← ExpressionSyntax.splitField field "expected an image field"
      let image ← if binder.getId == old.getId then `(ChangeImage.before)
        else if binder.getId == new.getId then `(ChangeImage.after)
        else Macro.throwErrorAt field "unknown change image"
      cols := cols.push (← `(($(quote (Schema.label label)), $image, path% $path)))
    `(Stream.updates (UpdateProjection.define $id $rev $entity (path% $a) [$cols,*]))

end

/-- Select the logical key from the projection, without naming a table or route. -/
scoped macro "materialize" q:term:max "{" &"key" ":=" key:ident ","?
    &"maintenance" ":=" policy:term "}" : term =>
  `(Materialization.define $q (path% $key) $policy)

/-- Materialize retained facts by occurrence, independently of the public GET. -/
scoped macro "materialize" stream:term:max "{" &"identity" ":=" "." &"occurrence" ","?
    &"maintenance" ":=" policy:term "}" : term =>
  `(StreamView.mk $stream $policy none)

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
  /-- Non-unique equality lookups on direct text fields of this schema. -/
  indexes : List (Path schema.shape text) := []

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
  /-- Canonically ordered fields requiring a secondary access path. -/
  indexes : List String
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
  /-- A secondary field must be direct, distinct and outside the logical key. -/
  | invalidIndex (subject : IR.Ref) (path : List String)
  /-- The selected authority cannot install and verify this access path. -/
  | unsupportedIndexes (subject : IR.Ref) (resource : String) (fields : List String)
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
    | [] => decisions := decisions.push ⟨subject, fallback, app.partition, [.scope], .inherited, [], []⟩
    | [b] =>
      unless (← contract entity) == (← contract b.entity) do throw (.conflictingContract subject)
      let parts ← (b.partitionBy.resolve b.entity none).mapError (.routing subject b.resource ·)
      let mut fields := []
      for path in b.indexes do
        let some field := path.directName | throw (.invalidIndex subject path.segments)
        if some field == entity.identity.directName || some field == entity.partition.directName ||
            field.trimAscii.isEmpty || field.contains '\x00' || fields.contains field then
          throw (.invalidIndex subject path.segments)
        fields := field :: fields
      decisions := decisions.push ⟨subject, b.resource, app.partition, parts, .declared, b.independent,
        fields.mergeSort (· ≤ ·)⟩
    | _ => throw (.duplicateBinding subject)
  for b in bindings do
    unless decisions.any (·.subject == b.subject) do throw (.unknownSubject b.subject)
  return decisions.toList

/-- Fields supplied by an import. Trusted scope is injected after projection. -/
def importShape (entity : Entity s) : Shape :=
  omitScope s.shape
where
  omitScope : Shape → Shape
    | .nil => .nil
    | .field name kind rest =>
      if some name == entity.partition.directName then rest
      else .field name kind (omitScope rest)

/-- A typed transition dependency and two source selectors. Occurrences
identify logical requests across retries independently of subject identity. -/
structure Invocation (entity : Entity s) (input : Shape) where
  /-- Schema projected by the import. -/
  {command : Schema}
  /-- Transition event contracts. -/
  {events : Events}
  /-- Domain outcome contract. -/
  {outcome : Contract}
  /-- Application operation, independent of transport. -/
  transition : Command (.declared entity) command events outcome
  /-- Local entity identity within the trusted application scope. -/
  key : Path input text
  /-- Stable identity for this source operation. -/
  occurrence : Path input text

/-- Provision, write whole rows or invoke a command. Linking replaces
the typed invocation with an exact reference and portable selectors. -/
inductive ImportMode (I : Type) where
  /-- Provision a fresh store with all declared roots. -/
  | seed
  /-- Require the logical identity to be absent. -/
  | insert
  /-- Create a missing row or replace its complete state. -/
  | upsert
  /-- Execute a transition and retain its original decision on retry. -/
  | invoke : I → ImportMode I
  deriving BEq, Lean.ToJson

/-- State writes omit scope. Invocations produce the command's fields only. -/
abbrev ImportMode.output (entity : Entity s) {input : Shape} :
    ImportMode (Invocation entity input) → Shape
  | .invoke call => call.command.shape
  | _ => importShape entity

/-- Which ordered writes share a transaction in an installed store. -/
inductive ImportUnit where
  /-- All rows of the document, including every target. -/
  | document
  /-- Each individual operation. -/
  | row
  /-- At most this many consecutive operations, in linked order. -/
  | batch : Nat → ImportUnit
  /-- One target root and its entire ordered storage partition key. -/
  | partition
  deriving BEq, Lean.ToJson

/-- Transaction boundary and isolation are independent choices. -/
structure ImportScope where
  /-- Grouping precedes execution. -/
  unit : ImportUnit := .document
  /-- One attempt per group. -/
  isolation : IR.Isolation := .readCommitted
  deriving BEq, Lean.ToJson

/-- One required array. The catalog names other raw arrays in the same
document. No expression can read a projected row or a live repository. -/
structure Import where
  /-- Exact entity schema, retained through deployment linking. -/
  {schema : Schema}
  /-- Top-level JSON member. -/
  collection : String
  /-- Target root, independent of any public operation. -/
  entity : Entity schema
  /-- Shape of one input object, before projection. -/
  input : Shape
  /-- Named collections available to this projection. -/
  catalog : Shape
  /-- Write intent belongs to the deployment, never to input data. -/
  mode : ImportMode (Invocation entity input) := .seed
  /-- Fields in the order required by the selected operation. -/
  project : MultiEnrichment input catalog (mode.output entity)
  /-- One policy shared by all mappings. Omission retains whole-document publication. -/
  scope? : Option ImportScope := none

/-- Invoke a typed command for each row, in array order. -/
def invokeFrom (collection : String) {entity : Entity s} {cmd : Schema}
    (op : Command (.declared entity) cmd events outcome) {input catalog : Shape}
    (key occurrence : Path input text) (project : MultiEnrichment input catalog cmd.shape) : Import :=
  { collection, entity, input, catalog, mode := .invoke ⟨op, key, occurrence⟩, project }

/-- Seed using single-row lookups over a typed catalog of document arrays.
A missing match requires an explicit fallback. Multiple matches always fail. -/
def seedWith (collection : String) (entity : Entity s) {input catalog : Shape}
    (project : MultiEnrichment input catalog (importShape entity)) : Import :=
  { collection, entity, input, catalog, mode := .seed, project }

/-- Import rows from a named array. With no explicit source or projection
the input has the target's non-scope fields and uses the identity mapping. -/
def seedFrom (collection : String) (entity : Entity s)
    {input : Shape}
    (project : Mapping input (importShape entity) := by exact Mapping.identity _) : Import :=
  seedWith collection entity (values project)
where
  values : {t : Shape} → Mapping input t → MultiEnrichment input .nil t
    | _, .nil => .nil
    | _, .cons v rest => .cons (.value v) (values rest)

open scoped Portable.Wire

/-- A lookup introduces a second lexical binding only in its predicate
and selected expression. Paths retain segment boundaries in both bindings. -/
inductive ImportField (F : Type) where
  /-- A source-only expression. -/
  | value : Wire.Expr F → ImportField F
  /-- Relation name, predicate, selection and optional source-only fallback. -/
  | single : String → Wire.Expr F → Wire.Expr F → Option (Wire.Expr F) → ImportField F
  deriving Lean.ToJson

/-- Resolved transition and required text paths into the source. -/
structure ImportCall where
  /-- Exact command identity. -/
  target : IR.Ref
  /-- Subject path segments. -/
  key : List String
  /-- Retry identity path segments. -/
  occurrence : List String
  deriving BEq, Lean.ToJson

/-- Portable projection and write policy for one document array. -/
structure ImportPlan where
  /-- Operation to execute for every projected row. -/
  mode : ImportMode ImportCall
  /-- Absent on seeds and legacy whole-document mappings. -/
  scope? : Option ImportScope
  /-- Required JSON array. -/
  collection : String
  /-- Exact root and revision. -/
  subject : IR.Ref
  /-- Ordered source layout, including required but unprojected members. -/
  input : Wire.Layout
  /-- Required lookup arrays and their raw row layouts. -/
  relations : List (String × Wire.Layout)
  /-- Exact enum schemas for this mapping, including literal-only dependencies. -/
  enums : List EnumSchema
  /-- Target fields in declaration order, excluding trusted scope. -/
  fields : List (String × ImportField (List String))
  deriving Lean.ToJson

private def operand (e : Expr l r (.scalar k)) : IR.Lower (Wire.Expr (List String)) := do
  return Wire.expression Wire.selection (← IR.Expression.paths IR.useEnum e)

private def columns : {t : Shape} → MultiEnrichment s c t →
    IR.Lower (List (String × ImportField (List String)))
  | .nil, .nil => pure []
  | .field name (.scalar _) _, .cons v rest => do
    let field ← match v with
      | .value e => ImportField.value <$> operand e
      | .single rel pred e fallback => do
        pure (ImportField.single (← IR.direct rel) (← operand pred) (← operand e)
          (← fallback.mapM operand))
    return (name, field) :: (← columns rest)
  | _, _ => throw "import targets must be scalar"

private def relations : Shape → Except String (List (String × Shape))
  | .nil => pure []
  | .field name (.collection row) rest => return (name, row) :: (← relations rest)
  | .field name _ _ => throw s!"{name}: expected a lookup collection"

private def required : Shape → IR.Lower Unit
  | .nil => pure ()
  | .field _ (.scalar _) rest => required rest
  | .field _ (.object child) rest => do required child; required rest
  | .field name _ _ => throw s!"{name}: expected a scalar or required record"

private def Import.lower (i : Import) (m : EntityModule) (sources : List (String × Shape)) : Except String ImportPlan := do
  let build : IR.Lower ImportPlan := do
    let scope ← IR.direct i.entity.partition
    let identity ← IR.direct i.entity.identity
    if i.input.names.contains scope then throw s!"reserved scope field '{scope}'"
    IR.checkNames i.input
    IR.checkNames i.catalog
    required i.input
    let input ← Wire.nestedFields i.input
    let lookups ← sources.mapM fun (name, row) => do
      required row
      pure (name, ← Wire.nestedFields row)
    IR.admit false (i.mode.output i.entity)
    let fields ← columns i.project
    let mode : ImportMode ImportCall ← match i.mode with
      | .invoke call => do
        let target ← ofExcept (m.resolveCommand call.transition)
        pure (.invoke ⟨target, call.key.segments, call.occurrence.segments⟩)
      | .seed => pure .seed
      | .insert => pure .insert
      | .upsert => pure .upsert
    unless mode matches .invoke _ do
      unless fields.any (fun (name, expr) => name == identity && (expr matches .value (.entity _))) do
        throw "import identity must come directly from the source"
    return ⟨mode, i.scope?, i.collection, ⟨i.entity.id, i.entity.revision⟩, input, lookups,
      (← get).toList.map Prod.snd, fields⟩
  return (← build.run {} |>.mapError (fun err => s!"{i.collection}: {err}")).1

/-- A seed covers all roots and resolves all references in the document.
Installed-store batches may target a subset. Whole-row writes resolve
references against installed rows. Invocation batches bind command contracts.
All modes preserve application order and exact layouts. -/
def planImports (app : Application) (imports : List Import) : Except String (List ImportPlan) := do
  let first :: _ := imports | return []
  unless imports.all (·.scope? == first.scope?) do throw "conflicting import transaction scopes"
  if let some scope := first.scope? then
    if imports.any (fun i => i.mode matches .seed) then throw "seed cannot declare an import transaction scope"
    if let .batch n := scope.unit then
      unless 0 < n && n < 2^53 do throw "invalid import batch size"
  let fresh := imports.any (fun i => i.mode matches .seed)
  if fresh && imports.any (fun i => !(i.mode matches .seed)) then
    throw "cannot mix seed with installed imports"
  if imports.any (fun i => i.mode matches .invoke _) &&
      imports.any (fun i => !(i.mode matches .invoke _)) then
    throw "cannot mix invoke with whole-row writes"
  let mut plans : Array ImportPlan := #[]
  let mut layouts : Std.TreeMap String Shape := {}
  let mut enums : Std.TreeMap String EnumSchema := {}
  for m in app.entities do
    let .declared entity refs := m.root | throw "expected declared import root"
    let matchesRoot := imports.filter (·.entity.id == entity.id)
    if matchesRoot.isEmpty then
      if !fresh then continue
      throw s!"{entity.id}: missing seed import. Each application entity needs a seed. External read-only sources belong in catalog and readTable, outside Application.entities."
    let [i] := matchesRoot | throw s!"{entity.id}: duplicate import"
    -- Target contracts come from the application. An installed target
    -- can be absent from this document but never from the linked model.
    for ref in refs do
      unless app.entities.any (fun target => match target.root with
        | .declared e _ => e.id == ref.target.id && e.revision == ref.target.revision
        | .external _ => false) do
        throw s!"{entity.id}: missing import target '{ref.target.id}'"
    if i.collection.isEmpty || plans.any (·.collection == i.collection) then
      throw s!"{entity.id}: empty or duplicate import collection"
    let expected ← (contract entity).mapError (fun e => (Lean.toJson e).compress)
    let actual ← (contract i.entity).mapError (fun e => (Lean.toJson e).compress)
    unless expected == actual do
      throw s!"{i.collection}: conflicting import contract"
    let sources ← relations i.catalog
    let plan ← i.lower m sources
    for (name, row) in (i.collection, i.input) :: sources do
      if let some prior := layouts.get? name then
        unless prior == row do throw s!"{name}: conflicting import layout"
      layouts := layouts.insert name row
    enums := (← (plan.enums.forM IR.useEnum).run enums).2
    plans := plans.push plan
  unless plans.size == imports.length do throw "unknown import root"
  return plans.toList

end Cohesive.Storage

namespace Cohesive.ExpressionSyntax
open Lean Elab Term Parser.Term
open scoped Cohesive.ExpressionSyntax

private def partitionComponent (row : Ident) (value : Term) : MacroM Term := do
  match value with
  | `($s:str) => `(Storage.Partition.fixed $s)
  | `($field:ident) => `(Storage.Partition.field $(← boundPath row field))
  | _ => Macro.throwErrorAt value "expected a text field or literal partition component"

-- Partition labels document positions. Unlike a query's named parameters,
-- component order is physical and must remain exactly as authored.
private def partitionKey (row : Ident) (body : Term) : MacroM Term := do
  let `({ $fields:structInstField,* }) := body | return ← partitionComponent row body
  let mut names := #[]
  let mut parts := #[]
  for field in fields.getElems do
    let `(Parser.Term.structInstField| $name:ident := $value:term) := field
      | Macro.throwErrorAt field "expected a named partition component"
    names := names.push name
    parts := parts.push (← partitionComponent row value)
  Schema.checkFieldNames names
  let last :: rest := parts.toList.reverse | Macro.throwErrorAt body "empty partition key"
  rest.foldlM (fun right left => `(Storage.Partition.pair $left $right)) last

@[scoped term_elab Lean.Parser.Term.«fun»] private def elabPartition : TermElab := fun stx expected? => do
  let some ty := expected? | throwUnsupportedSyntax
  let ty ← if ty.isMVar then instantiateMVars ty else pure ty
  unless ty.isAppOfArity ``Storage.Partition 1 do throwUnsupportedSyntax
  let `(fun $row:ident => $body) := stx | throwErrorAt stx "expected a partition selector"
  elabTermEnsuringType (← liftMacroM <| partitionKey row body) ty

end Cohesive.ExpressionSyntax
