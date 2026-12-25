import Cohesive.Portable.EntityIR
import Cohesive.Relations.Plan

/-!
# Portable logical query definitions

The reference plan reads a typed snapshot through catalog slots. Here scans
name exact dependencies, paths are resolved segments and scalar terms use the
same executable fragment as transitions. Rows remain ordered bags. No hosted
snapshot, argument values, SQL dialect or placement choice enters the model.
-/
namespace Cohesive.Portable.IR.Query

/-- Left and right mean row and parameters, or the two inputs of a join.
A dotted label is a single segment. Only required records can be traversed. -/
abbrev Field := Selection (List String)

/-- Scalar expressions retain the exact result kind, including enum identity. -/
abbrev Term := Expression Field

/-- Scalar columns always carry a typed expression. Required records,
optional matches and collections can only be copied from a binding. -/
abbrev Column : Contract → Type
  | .scalar k => Term k
  | _ => Field

/-- Grouping excludes nested records and collections. -/
inductive Key : Contract → Type where
  /-- Equality uses the kind of the selected scalar. -/
  | scalar (value : Term k) : Key (.scalar k)

/-- Share the reference algebra. Key selectors address the grouped row,
while filters and operands address the original row and parameters. -/
abbrev Measure := Catalog.Reduction Term (fun _ => List String)

/-- Ordered logical operators indexed by invocation parameters and output
row. Lowering resolves source membership and lexical visibility before
dropping the Lean catalog slot and path witnesses. -/
inductive Node : Shape → Shape → Type where
  /-- Read one exact source in the invocation partition. -/
  | scan (source : Ref) : Node a r
  /-- Ordered window with paths relative to input and invocation. -/
  | page (input : Node a r) (spec : Catalog.Page (Catalog.PageColumn (List String))) : Node a r
  /-- Exact sum on a partition, excluding the current row when an order is supplied. -/
  | sumOver (name : String) (input : Node a r) (value : List String)
      (byKey order : List (Catalog.PageColumn (List String))) : Node a (.field name integer r)
  /-- Projected pairs with an optional same-shape fallback for unmatched left rows. -/
  | join (left : Node a l) (right : Node a r) (test : Term .flag)
      (matched : Projection Column out) (fallback : Option (Projection Column out)) : Node a out
  /-- A filter after grouping sees the grouped row. -/
  | filter (input : Node a r) (test : Term .flag) : Node a r
  /-- Compute one output row per input occurrence. -/
  | project (input : Node a r) (columns : Projection Column out) : Node a out
  /-- A miss contributes the required projection and an absent optional record.
  Only matched columns and the predicate can see the right binding. -/
  | leftJoin (name : String) (left : Node a l) (right : Node a r) (onRow : Term .flag)
      (required : Projection Column fields) (matched : Projection Column item) :
      Node a (.field name (.optional item) fields)
  /-- The empty key denotes one global group even on an empty input. -/
  | group (input : Node a r) (keys : Projection Key g) (measures : Projection Measure out) : Node a out
  /-- Only the explicit arguments enter the child scope. Its observation
  determines cardinality and the type of the newly bound field. -/
  | bind (name : String) (outer : Node a r) (child : Node b s)
      (args : Projection Column b) (mode : Catalog.Observe s k) : Node a (.field name k r)

/-- The source list retains snapshot order. The catalog records dependencies
including enum cases used only in predicates. -/
structure Definition where
  /-- Exact row contracts, including identity and partition selectors. -/
  sources : List EntityContract
  /-- Ordered invocation arguments. -/
  params : Shape
  /-- Ordered output with required, optional and collection fields. -/
  result : Shape
  /-- Checked logical tree before physical planning. -/
  plan : Node params result
  /-- Enum dependencies gathered from all inputs and expressions. -/
  enums : Std.TreeMap String EnumSchema

/-- Query identity and diagnostic source surround the semantic payload. -/
abbrev Document := IR.Document Definition

private def sameColumn : {k : Contract} → Column k → Column k → Bool
  | .scalar _, a, b => a == b
  | .object _, a, b | .nullable _, a, b | .optional _, a, b | .collection _, a, b => a == b

private def sameKey : {k : Contract} → Key k → Key k → Bool
  | _, .scalar a, .scalar b => a == b

private def sameMeasure : {k : Contract} → Measure k → Measure k → Bool
  | _, .keyField a, .keyField b => a == b
  | _, .count, .count => true
  | _, .countDistinct (k := k) a, .countDistinct (k := l) b =>
    if h : l = k then a == (h ▸ b) else false
  | _, .sum a, .sum b | _, .min a, .min b | _, .max a, .max b
  | _, .avgFloor a, .avgFloor b => a == b
  | _, .any a, .any b | _, .all a, .all b => a == b
  | _, .filter p a, .filter q b => p == q && sameMeasure a b
  | _, _, _ => false

-- Compare intermediate labels and types too. A later projection can hide a
-- changed grouping key, argument contract or optional field from the result.
private def sameMode : Catalog.Observe s k → Catalog.Observe t j → Bool
  | .scalar, .scalar | .collect, .collect | .existsRow, .existsRow => true
  | _, _ => false

private def same : {a r b s : Shape} → Node a r → Node b s → Bool
  | _, _, _, _, .sumOver n x f k o, .sumOver m y g j p =>
    n == m && f == g && k == j && o == p && same x y
  | _, _, _, _, .join l r p a b, .join x y q c d =>
    p == q && sameFields sameColumn a c && same l x && same r y &&
      match b, d with
      | none, none => true
      | some u, some v => sameFields sameColumn u v
      | _, _ => false
  | _, _, _, _, .page x p, .page y q => p == q && same x y
  | _, _, _, _, .scan x, .scan y => x == y
  | _, _, _, _, .filter x p, .filter y q => p == q && same x y
  | _, _, _, _, .project x xs, .project y ys => sameFields sameColumn xs ys && same x y
  | _, _, _, _, .leftJoin n l r p a b, .leftJoin m x y q c d =>
    n == m && p == q && sameFields sameColumn a c && sameFields sameColumn b d && same l x && same r y
  | _, _, _, _, .group x k a, .group y j b =>
    sameFields sameKey k j && sameFields sameMeasure a b && same x y
  | _, _, _, _, .bind n x y a u, .bind m l r b v =>
    n == m && sameMode u v && sameFields sameColumn a b && same x l && same y r
  | _, _, _, _, _, _ => false

/-- Fold operator requirements across both branches, including correlated children. -/
def Node.anyOperator (test : ∀ {a r}, Node a r → Bool) (node : Node a r) : Bool :=
  test node || match node with
    | .scan .. => false
    | .sumOver _ x .. | .filter x _ | .page x _ | .project x _ | .group x _ _ => x.anyOperator test
    | .join x y .. | .leftJoin _ x y _ _ _ | .bind _ x y _ _ => x.anyOperator test || y.anyOperator test

instance : BEq Definition where
  beq a b := a.params == b.params && a.result == b.result && a.sources == b.sources &&
    a.enums.toList == b.enums.toList && same a.plan b.plan

end Cohesive.Portable.IR.Query
