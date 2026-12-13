import Std

namespace Cohesive

/-- A schema is an ordered list of named scalar contracts. -/
inductive Scalar where
  | flag | integer | text
  deriving DecidableEq, Repr

abbrev Scalar.Val : Scalar → Type
  | .flag => Bool
  | .integer => Int
  | .text => String

abbrev Schema := List (String × Scalar)

abbrev Row : Schema → Type
  | [] => Unit
  | (_, k) :: tail => k.Val × Row tail

/-- A resolved slot carries its contract and membership in the exact schema. -/
inductive Field : Schema → Scalar → Type where
  | here : Field ((name, k) :: tail) k
  | next : Field tail k → Field (head :: tail) k

def Field.read : Field s k → Row s → k.Val
  | .here, r => r.1
  | .next f, r => f.read r.2

def Field.write : Field s k → k.Val → Row s → Row s
  | .here, v, r => (v, r.2)
  | .next f, v, r => (r.1, f.write v r.2)

theorem Field.read_write (f : Field s k) (v : k.Val) (r : Row s) :
    f.read (f.write v r) = v := by
  induction f with
  | here => rfl
  | next f ih => exact ih v r.2

/-- Two explicit bindings, used for entity/command and left/right join inputs. -/
inductive Expr (l r : Schema) : Scalar → Type where
  | lit : k.Val → Expr l r k
  | left : Field l k → Expr l r k
  | right : Field r k → Expr l r k
  | eq : Expr l r k → Expr l r k → Expr l r .flag
  | add : Expr l r .integer → Expr l r .integer → Expr l r .integer
  | both : Expr l r .flag → Expr l r .flag → Expr l r .flag

def Scalar.equal : (k : Scalar) → k.Val → k.Val → Bool
  | .flag, a, b => a == b
  | .integer, a, b => a == b
  | .text, a, b => a == b

def Expr.eval (x : Row l) (y : Row r) : Expr l r k → k.Val
  | .lit v => v
  | .left f => f.read x
  | .right f => f.read y
  | .eq a b => Scalar.equal _ (a.eval x y) (b.eval x y)
  | .add a b => (a.eval x y : Int) + b.eval x y
  | .both a b => (a.eval x y : Bool) && b.eval x y

end Cohesive
