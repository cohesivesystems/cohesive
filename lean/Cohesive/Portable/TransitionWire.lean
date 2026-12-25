import Cohesive.Model.Json
import Cohesive.Portable.TransitionIR
import Cohesive.Portable.SchemaWire

/-!
# Portable expression and transition codecs

The indexed IR proves field and result types. This projection erases those
indices and retains the operand order that Rust checks at admission. Constructor
names below are stable wire tags. Anonymous arrows give Lean's derived encoder
the same positional payloads as Serde. Keep the names and arities pinned.
-/
namespace Cohesive.Portable.Wire
open Lean (Json toJson)

/-- A scalar with its encoding evidence. Enum defaults use external tokens.
Enum expressions use `Expr.case` instead so admission checks their identity. -/
structure Literal where
  /-- Determines the representation of the scalar. -/
  kind : Scalar
  /-- Value at the exact kind. -/
  value : kind.Val

instance : Lean.ToJson Literal := ⟨fun l => encodeScalar l.kind l.value⟩

/-- Expressions share their two lexical roots across consumers. A field
operand is a name for transitions and a path for relational expressions. -/
inductive Expr (F : Type) where
  /-- Scalar literal. -/
  | lit : Literal → Expr F
  /-- Enum ID followed by semantic case ID. -/
  | «case» : String → String → Expr F
  /-- Select from the original observation or left binding. -/
  | entity : F → Expr F
  /-- Select from the normalized input or right binding. -/
  | command : F → Expr F
  /-- Equality at one scalar kind. -/
  | eq : Expr F → Expr F → Expr F
  /-- Inclusive integer comparison. -/
  | le : Expr F → Expr F → Expr F
  /-- Short-circuit conjunction. -/
  | both : Expr F → Expr F → Expr F
  /-- Evaluate the predicate and only the selected alternative. -/
  | choose : Expr F → Expr F → Expr F → Expr F
  /-- Exact positive unit conversion. -/
  | scaleBy : Expr F → Nat → Expr F
  /-- Checked addition under the arithmetic profile. -/
  | add : Expr F → Expr F → Expr F
  /-- Checked subtraction under the arithmetic profile. -/
  | sub : Expr F → Expr F → Expr F
  deriving Lean.ToJson

/-- Erase result indices after checking the expression. The caller supplies
the lexical binding projection for its evaluation context. -/
def expression (field : F → Expr G) : {k : Scalar} → IR.Expression F k → Expr G
  | .enumeration e, .lit v => .«case» e.id v.id
  | k, .lit v => .lit ⟨k, v⟩
  | _, .field p => field p
  | _, .eq a b => .eq (expression field a) (expression field b)
  | _, .le a b => .le (expression field a) (expression field b)
  | _, .both a b => .both (expression field a) (expression field b)
  | _, .choose p a b => .choose (expression field p) (expression field a) (expression field b)
  | _, .scaleBy a n => .scaleBy (expression field a) n
  | _, .add a b => .add (expression field a) (expression field b)
  | _, .sub a b => .sub (expression field a) (expression field b)

/-- Ordered record event and exact outcome enum ID for closed commands. -/
structure Outputs where
  /-- Emitted field names and kinds in declaration order. -/
  event? : Option Layout
  /-- Named alternatives use exact references and ordered payload fields.
  Exactly one of the anonymous and named forms must be present. -/
  events? : Option (List (IR.Ref × Layout))
  /-- Catalog ID of the closed outcome. -/
  outcome : String
  deriving Lean.ToJson

/-- The text form is an expression object. An anonymous projection starts
with a field pair or is empty. A named projection starts with a reference
object, so these three shapes are disjoint even with no payload fields. -/
inductive Emission (F : Type) where
  /-- Legacy text intent. -/
  | text : Expr F → Emission F
  /-- One expression per event field. -/
  | record : List (String × Expr F) → Emission F
  /-- A reference object followed by the exact projection for that event. -/
  | named : IR.Ref → List (String × Expr F) → Emission F

instance [Lean.ToJson F] : Lean.ToJson (Emission F) where
  toJson
    | .text e => toJson e
    | .record columns => toJson columns
    | .named target columns => toJson (target, columns)

/-- Finite transition program. Writes target a private candidate. All
expressions continue to read the original bindings. -/
inductive Body (F : Type) where
  /-- Target field, replacement and continuation. -/
  | set : F → Expr F → Body F → Body F
  /-- Append an intent before continuing. -/
  | emit : Emission F → Body F → Body F
  /-- Predicate, true continuation and false continuation. -/
  | branch : Expr F → Body F → Body F → Body F
  /-- Terminal outcome ID. -/
  | ret : String → Body F
  deriving Lean.ToJson

/-- Positional default applied before rule evaluation. -/
structure Substitution where
  /-- Direct command field. -/
  field : String
  /-- Missing and explicit null are independent. -/
  trigger : IR.Transition.Trigger
  /-- Replacement encoded as a command input. -/
  value : Literal

/-- Stable trigger spelling shared by both encoders. -/
def triggerTag : IR.Transition.Trigger → String
  | .missing => "missing"
  | .nullValue => "null"

instance : Lean.ToJson Substitution where
  toJson d := .arr #[.str d.field, .str (triggerTag d.trigger), toJson d.value]

/-- Direct command tests. Integer ranges belong to the refinement catalog. -/
inductive Test (F : Type) where
  /-- Boolean expression over normalized command fields. -/
  | predicate : Expr F → Test F
  /-- Inclusive UTF-16 length limits. -/
  | length : Nat → Nat → Test F
  /-- Inclusive collection size limits. -/
  | count : Nat → Nat → Test F
  deriving Lean.ToJson

/-- Ordered input rule and its diagnostic. -/
structure Rule (F : Type) where
  /-- Destination of a failed check. -/
  field : F
  /-- Validation condition. -/
  test : Test F
  /-- Stable error code. -/
  code : String
  /-- Explanation for the caller. -/
  message : String
  deriving Lean.ToJson

/-- Input normalization followed by ordered validation. -/
structure Validation where
  /-- Independent substitutions in declaration order. -/
  defaults : List Substitution
  /-- Checks run after schema refinements. -/
  rules : List (Rule String)
  deriving Lean.ToJson

/-- Flattened operation and owner identities for a named point read. -/
structure Read where
  /-- Projection identity. -/
  id : String
  /-- Exact revision of the projection. -/
  revision : Nat
  /-- Owning declared entity. -/
  target : String
  /-- Exact revision of the owning row contract. -/
  targetRevision : Nat
  /-- Compact direct selectors. Empty when the expression projection is present. -/
  columns : List (String × String)
  /-- Complete ordered projection if any output requires computation. -/
  computed? : Option (List (String × Expr String)) := none
  deriving Lean.ToJson

end Cohesive.Portable.Wire
