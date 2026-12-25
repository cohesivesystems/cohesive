import Cohesive.Model.Enum

namespace Cohesive

/-- Primitive leaf types. -/
inductive Scalar where
  /-- Boolean with JSON tokens `true` and `false`. -/
  | flag
  /-- Mathematical integer. Each target must check its own representable range. -/
  | integer
  /-- Unicode string compared by exact equality. -/
  | text
  /-- A member of an exact enum schema, encoded by its declared wire token. -/
  | enumeration (schema : EnumSchema)
  deriving DecidableEq, Repr

/-- Lean carrier of a scalar. The enum parameter keeps unrelated case sets distinct. -/
abbrev Scalar.Val : Scalar → Type
  | .flag => Bool
  | .integer => Int
  | .text => String
  | .enumeration e => Case e

mutual
  /-- A scalar, a required or optional record, or an ordered list of records. -/
  inductive Contract where
    /-- A primitive leaf with no child fields. -/
    | scalar (k : Scalar)
    /-- A projected scalar from a zero-or-one lookup. Absence is explicit JSON null. -/
    | nullable (k : Scalar)
    /-- A required nested record with the given ordered fields. -/
    | object (fields : Shape)
    /-- One whole record when present. A missing join partner contributes `none`. -/
    | optional (fields : Shape)
    /-- An ordered sequence of records with a common element shape. Duplicates are retained. -/
    | collection (element : Shape)
  /-- Ordered schema data, independent of any particular record. -/
  inductive Shape where
    /-- End of the field list. Its record value is `()`. -/
    | nil
    /-- Prepend a named contract. Position determines the corresponding slot in the record. -/
    | field (name : String) (type : Contract) (rest : Shape)
end

deriving instance DecidableEq for Contract, Shape

mutual
  /-- Interpret the contract as a Lean type, recursively through records and collections. -/
  abbrev Value : Contract → Type
    | .scalar k => k.Val
    | .nullable k => Option k.Val
    | .object s => Record s
    | .optional s => Option (Record s)
    | .collection s => List (Record s)
  /-- A right-nested tuple in field order, terminated by `Unit`. Field names live in the shape. -/
  abbrev Record : Shape → Type
    | .nil => Unit
    | .field _ k rest => Value k × Record rest
end

/-- A resolved field selection. Down composes paths through a required object. -/
inductive Path : Shape → Contract → Type where
  /-- Select the first field of the current shape. -/
  | here : Path (.field name k rest) k
  /-- Skip one sibling, preserving the selected contract. -/
  | next : Path rest k → Path (.field name h rest) k
  /-- Read a required child object and continue selecting inside its shape. -/
  | down : Path s (.object child) → Path child k → Path s k

/-- Keep field boundaries, including a literal dot inside a label. -/
def Path.segments : Path s k → List String
  | .here (name := n) => [n]
  | .next p => p.segments
  | .down p q => p.segments ++ q.segments

/-- Read the selected value. A well-typed path into a record needs no runtime name lookup. -/
def Path.read : Path s k → Record s → Value k
  | .here, r => r.1
  | .next p, r => p.read r.2
  | .down p q, r => q.read (p.read r)

/-- Return a record with just the selected value replaced, rebuilding its enclosing objects. -/
def Path.write : Path s k → Value k → Record s → Record s
  | .here, v, r => (v, r.2)
  | .next p, v, r => (r.1, p.write v r.2)
  | .down p q, v, r => p.write (q.write v (p.read r)) r

theorem Path.read_write (p : Path s k) (v : Value k) (r : Record s) :
    p.read (p.write v r) = v := by
  induction p with
  | here => rfl
  | next p ih => exact ih v r.2
  | down p q hp hq => simp only [read, write, hp, hq]

/-- Use a closed enum schema as a field or result contract. -/
abbrev enumeration (e : EnumSchema) := Contract.scalar (.enumeration e)
/-- String contract for declarations and typed paths. -/
abbrev text := Contract.scalar .text
/-- Integer contract without a range refinement. -/
abbrev integer := Contract.scalar .integer
/-- Embed a record shape as one value, for example a transition event. -/
abbrev object := Contract.object
/-- Declare an ordered list of records with the supplied element shape. -/
abbrev collection := Contract.collection
/-- Boolean contract for fields, predicates and guards. -/
abbrev flag := Contract.scalar .flag

/-- Immediate field names in declaration order. Nested names remain scoped to their child shape. -/
def Shape.names : Shape → List String
  | .nil => []
  | .field n _ tail => n :: tail.names

/-- Sibling names are unique at every depth, including in imported shapes. -/
def Shape.WellFormed : Shape → Prop
  | .nil => True
  | .field n k tail => n ∉ tail.names ∧ tail.WellFormed ∧
    match k with
    | .scalar _ | .nullable _ => True
    | .object child | .optional child | .collection child => child.WellFormed

/-- Two explicit bindings, used for entity/command and left/right join inputs. -/
inductive Expr (l r : Shape) : Contract → Type where
  /-- Embed a value of the expected contract, including a schema-indexed enum case. -/
  | lit : Value k → Expr l r k
  /-- Read the left binding, which is the original state in a transition. -/
  | left : Path l k → Expr l r k
  /-- Read the right binding, which is the normalized command in a transition. -/
  | right : Path r k → Expr l r k
  /-- Compare two values of the same scalar type. -/
  | eq : Expr l r (.scalar k) → Expr l r (.scalar k) → Expr l r flag
  /-- Multiply an integer by a positive constant unit conversion factor. -/
  | scaleBy : Expr l r integer → Nat → Expr l r integer
  /-- Exact integer addition. Portable transitions must establish intermediate range safety. -/
  | add : Expr l r integer → Expr l r integer → Expr l r integer
  /-- Exact integer subtraction, including negative results. -/
  | sub : Expr l r integer → Expr l r integer → Expr l r integer
  /-- Inclusive integer comparison. -/
  | le : Expr l r integer → Expr l r integer → Expr l r flag
  /-- Prepend a computed field to an object expression in declaration order. -/
  | cons : Expr l r k → Expr l r (.object tail) → Expr l r (.object (.field name k tail))
  /-- Capture the entire left binding as a record value. -/
  | snapshot : Expr l r (.object l)
  /-- Select a field of a computed object. -/
  | get : Path s k → Expr l r (.object s) → Expr l r k
  /-- Construct a new object by replacing one field in the supplied object expression. -/
  | put : Path s k → Expr l r k → Expr l r (.object s) → Expr l r (.object s)
  /-- Evaluate the predicate and use only the selected scalar branch. -/
  | choose : Expr l r flag → Expr l r (.scalar k) → Expr l r (.scalar k) → Expr l r (.scalar k)
  /-- Conjunction. A false first operand skips the second operand. -/
  | both : Expr l r flag → Expr l r flag → Expr l r flag

/-- Compare values within one scalar contract. Enum equality uses cases of the same schema. -/
def Scalar.equal : (k : Scalar) → k.Val → k.Val → Bool
  | .flag, a, b => a == b
  | .integer, a, b => a == b
  | .text, a, b => a == b
  | .enumeration _, a, b => a == b

/-- Evaluate with immutable left and right bindings. Integer operations use Lean `Int`. -/
def Expr.eval (x : Record l) (y : Record r) : Expr l r k → Value k
  | .lit v => v
  | .left f => f.read x
  | .right f => f.read y
  | .eq a b => Scalar.equal _ (a.eval x y) (b.eval x y)
  | .scaleBy a n => (a.eval x y : Int) * n
  | .add a b => (a.eval x y : Int) + b.eval x y
  | .sub a b => (a.eval x y : Int) - b.eval x y
  | .le a b => decide ((a.eval x y : Int) ≤ b.eval x y)
  | .cons a b => (a.eval x y, b.eval x y)
  | .snapshot => x
  | .get p a => p.read (a.eval x y)
  | .put p v a => p.write (v.eval x y) (a.eval x y)
  | .choose p a b => if p.eval x y then a.eval x y else b.eval x y
  | .both a b => (a.eval x y : Bool) && b.eval x y

/-- Rebind both inputs in one traversal. Separate selectors allow projection
fusion to inline just the referenced fields. -/
def Expr.subst (whole : Expr l r (.object s))
    (readLeft : ∀ {t}, Path s t → Expr l r t)
    (readRight : ∀ {t}, Path c t → Expr l r t) : Expr s c k → Expr l r k
  | .lit v => .lit v
  | .left p => readLeft p
  | .right p => readRight p
  | .snapshot => whole
  | .cons a b => .cons (subst whole readLeft readRight a) (subst whole readLeft readRight b)
  | .get p a => .get p (subst whole readLeft readRight a)
  | .put p v a => .put p (subst whole readLeft readRight v) (subst whole readLeft readRight a)
  | .eq a b => .eq (subst whole readLeft readRight a) (subst whole readLeft readRight b)
  | .scaleBy a n => .scaleBy (subst whole readLeft readRight a) n
  | .add a b => .add (subst whole readLeft readRight a) (subst whole readLeft readRight b)
  | .sub a b => .sub (subst whole readLeft readRight a) (subst whole readLeft readRight b)
  | .le a b => .le (subst whole readLeft readRight a) (subst whole readLeft readRight b)
  | .both a b => .both (subst whole readLeft readRight a) (subst whole readLeft readRight b)
  | .choose p a b => .choose (subst whole readLeft readRight p) (subst whole readLeft readRight a) (subst whole readLeft readRight b)

theorem Expr.subst_eval (whole : Expr l r (.object s))
    (readLeft : ∀ {t}, Path s t → Expr l r t)
    (readRight : ∀ {t}, Path c t → Expr l r t) (a : Expr s c k)
    (x : Record l) (y : Record r) (u : Record s) (v : Record c)
    (hw : whole.eval x y = u)
    (hl : ∀ {t} (p : Path s t), (readLeft p).eval x y = p.read u)
    (hr : ∀ {t} (p : Path c t), (readRight p).eval x y = p.read v) :
    (Expr.subst whole readLeft readRight a).eval x y = a.eval u v := by
  induction a <;> simp_all only [subst, eval]

end Cohesive
