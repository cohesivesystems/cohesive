import Cohesive.Portable.Requirements
import Cohesive.Portable.Lower

/-!
# Relational query wire layout

The indexed query IR owns typing and scope. These positional constructors
fix JSON tags and operand order for Lean export and Rust codec generation.
Lists of named columns are sequences since slot order is observable.
-/
namespace Cohesive.Portable.Wire.Relational

/-- The observation determines the new binding's cardinality. -/
inductive Mode where
  /-- Exactly one row, otherwise a cardinality failure. -/
  | scalar
  /-- Every row in encounter order, including duplicates. -/
  | collect
  /-- Whether the child returned any rows. -/
  | «exists»
  deriving Lean.ToJson

/-- Group keys address the grouped layout. All expression operands address
input rows and parameters. `F` denotes path segments before admission and
dense slots in the prepared Rust tree. -/
inductive Measure (F : Type) where
  /-- Read a grouping key. -/
  | key : F → Measure F
  /-- Count contributing occurrences. -/
  | count
  /-- Count distinct scalar values. -/
  | countDistinct : Expr F → Measure F
  /-- Sum checked integers. -/
  | sum : Expr F → Measure F
  /-- Least contributing integer. -/
  | min : Expr F → Measure F
  /-- Greatest contributing integer. -/
  | max : Expr F → Measure F
  /-- Round the mean toward negative infinity. -/
  | avgFloor : Expr F → Measure F
  /-- Existential boolean reduction. -/
  | any : Expr F → Measure F
  /-- Universal boolean reduction. -/
  | all : Expr F → Measure F
  /-- Restrict the input to this measure alone. -/
  | filter : Expr F → Measure F → Measure F
  deriving Lean.ToJson

/-- Ordered logical tree. Source operands `S` bind independently of field
operands `F`, so Rust reuses the same tree with table and column slots. -/
inductive Node (F S : Type) where
  /-- An exact entity revision on the wire. -/
  | scan : S → Node F S
  /-- Ordered page with resolved sort and continuation fields. -/
  | page : Node F S → Catalog.Page (Catalog.PageColumn F) → Node F S
  /-- Partition total or strictly preceding sum. -/
  | sumOver : String → Node F S → F → List (Catalog.PageColumn F) → List (Catalog.PageColumn F) → Node F S
  /-- A missed pair produces either no output or one fallback row. -/
  | join : Node F S → Node F S → Expr F → List (String × Expr F) →
      Option (List (String × Expr F)) → Node F S
  /-- Retain matching occurrences. -/
  | filter : Node F S → Expr F → Node F S
  /-- Named output expressions in slot order. -/
  | project : Node F S → List (String × Expr F) → Node F S
  /-- Optional binding name, inputs, predicate, required and matched columns. -/
  | leftJoin : String → Node F S → Node F S → Expr F →
      List (String × Expr F) → List (String × Expr F) → Node F S
  /-- An empty key list means one global group. -/
  | group : Node F S → List (String × Expr F) → List (String × Measure F) → Node F S
  /-- Only the explicit arguments populate the child's parameter layout. -/
  | bind : String → Node F S → Node F S → Layout → List (String × Expr F) → Mode → Node F S
  deriving Lean.ToJson

/-- Identical payload for standalone and embedded queries. The receiver must
infer the output independently before it can trust the result declaration. -/
structure QuerySpec where
  /-- Exact query identity. -/
  query : IR.Ref
  /-- Declaration location used in diagnostics. -/
  source : String
  /-- Ordered capabilities required for admission. -/
  «requires» : List IR.Capability
  /-- Enum closure in stable ID order, including literal-only dependencies. -/
  enums : List EnumSchema
  /-- Snapshot layout in catalog order. -/
  entities : List Entity
  /-- Named invocation arguments in slot order. -/
  params : Layout
  /-- Claimed output, including nested results. -/
  result : Layout
  /-- Exact source references and paths as lists of individual names. -/
  plan : Node (List String) IR.Ref
  deriving Lean.ToJson

end Cohesive.Portable.Wire.Relational
