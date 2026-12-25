import Cohesive.Portable.Expression
import Cohesive.Storage.Materialization
import Cohesive.Portable.SchemaIR

/-!
# Portable entity contracts

A declaration fixes the keys and exact schema. Module-owned references
select row addresses within the source partition. Their targets need no
local repository, only an exact contract. A root may reference itself.
-/
namespace Cohesive.Portable.IR

/-- The complete row contract used when comparing entity references.
Module state and repository policy do not participate in reference equality. -/
structure EntityContract where
  /-- External name or versioned root with exact key selectors. -/
  subject : Subject
  /-- Row fields, enum definitions and resolved refinements. -/
  schema : SchemaDefinition
  deriving BEq

/-- Stable entity type name, distinct from a row ID. -/
def EntityContract.id (e : EntityContract) : String :=
  match e.subject with
  | .external name => name
  | .declared target .. => target.id

/-- All declarations under one ID must agree on the revision and the entire
contract, even when they were encountered through different references. -/
def EntityContract.register (e : EntityContract) (catalog : Std.TreeMap String EntityContract) :
    Except String (Std.TreeMap String EntityContract) := do
  if let some existing := catalog[e.id]? then
    unless existing == e do throw s!"conflicting definitions for entity '{e.id}'"
    return catalog
  return catalog.insert e.id e

/-- A direct local ID on the source row. The target uses the source partition.
No lookup or existence guarantee is implied by a reference. -/
structure EntityReference where
  /-- Source text field holding the local ID. -/
  field : String
  /-- Exact target identity, key selectors and field contracts. -/
  target : EntityContract
  deriving BEq

/-- Scalar-only projections preserve the expression kind at each position. -/
inductive ScalarColumn (F : Type) : Contract → Type where
  /-- Typed expression with field selectors in the enclosing lexical scope. -/
  | scalar (value : Expression F k) : ScalarColumn F (.scalar k)

/-- Compare output labels and contracts before comparing their expressions. -/
def sameFields (eq : ∀ {k}, f k → f k → Bool) :
    Projection f a → Projection f b → Bool
  | .nil, .nil => true
  | .cons (name := n) (k := k) x xs, .cons (name := m) (k := l) y ys =>
    n == m && (if h : l = k then eq x (h ▸ y) else false) && sameFields eq xs ys
  | _, _ => false

/-- Portable point projection. Keep output type and field order even when
the current reader can reconstruct those types from the source. -/
structure ReadDefinition where
  /-- Exact query identity. -/
  target : Ref
  /-- Full row contract against which paths were resolved. -/
  owner : EntityContract
  /-- Projected contracts in declaration order. -/
  result : Shape
  /-- One typed expression for each output field. -/
  columns : Projection (ScalarColumn String) result

instance : BEq ReadDefinition where
  beq a b := a.target == b.target && a.owner == b.owner &&
    sameFields (fun | .scalar x, .scalar y => x == y) a.columns b.columns

/-- Resolved query, identity field and required visibility. The key is logical. -/
structure Materialization where
  /-- The query determines both the result layout and the stable identity. -/
  projection : ReadDefinition
  /-- Direct result label selecting the source entity identity. -/
  key : String
  /-- Guarantee independent of the realizing store. -/
  maintenance : Storage.Maintenance
  deriving BEq

/-- A typed creation template for an absent subject. Only the identity field
is supplied by the host. The owner schema determines every value's type. -/
structure Initializer where
  /-- Exact creation operation identity. -/
  target : Ref
  /-- The entity whose identity slot must be vacant. -/
  owner : EntityContract
  /-- Full initial observation including the declared partition. -/
  initial : Record owner.schema.shape

instance : BEq Initializer where
  beq a b := a.target == b.target && a.owner == b.owner &&
    if h : b.owner.schema.shape = a.owner.schema.shape then
      sameRecord a.owner.schema.shape a.initial (h ▸ b.initial)
    else false

/-- Entity-owned semantics independent of commands, endpoints and storage.
External bindings have no references, point reads or creation operations. -/
structure EntityDefinition where
  /-- Root state contract. -/
  root : EntityContract
  /-- Same-partition references sorted by source field. -/
  references : List EntityReference
  /-- Pure observation predicate shared by commands and initializers. -/
  invariant : Expression String .flag
  /-- Local IDs paired with typed initial rows in authoring order. -/
  seeds : List (String × Record root.schema.shape)
  /-- Point reads in module order. -/
  queries : List ReadDefinition := []
  /-- Absent-subject templates in module order. -/
  creates : List Initializer := []

/-- Resolve the direct domain without walking target rows or following a
recursive object graph. Shared targets and self references occupy one slot. -/
def EntityDefinition.register (d : EntityDefinition) (catalog : Std.TreeMap String EntityContract) :
    Except String (Std.TreeMap String EntityContract) := do
  let mut entities ← d.root.register catalog
  for link in d.references do entities ← link.target.register entities
  return entities

end Cohesive.Portable.IR
