import Cohesive.Portable.Application

namespace Cohesive.Portable.Arithmetic

/-- Portable integers use the signed 64-bit wire interval. Lean operations stay exact. -/
def fits (v : Expr s c integer) : Expr s c flag :=
  .both (.le (.lit Int64.minValue.toInt) v) (.le v (.lit Int64.maxValue.toInt))

-- Only direct scalar fields are readable by the portable expression evaluator.
private def integers : (s : Shape) → List (Path s integer)
  | .nil => []
  | .field _ (.scalar .integer) tail => .here :: (integers tail).map .next
  | .field _ _ tail => (integers tail).map .next

/-- Bound solver assignments to the integer inputs representable by a prepared plan. -/
def inputs (s c : Shape) : Expr s c flag :=
  let right := (integers c).foldr (fun p acc => Expr.both (fits (.right p)) acc)
    (Expr.lit (l := s) true)
  (integers s).foldr (fun p acc => .both (fits (.left p)) acc) right

-- None means this subtree needs no arithmetic checks, including for version selection.
private abbrev Check (s c : Shape) := Option (Expr s c flag)

private def all : Check s c → Check s c → Check s c
  | none, v | v, none => v
  | some a, some b => some (.both a b)

-- An unreachable expression cannot overflow at runtime. Guard each obligation with
-- the same branch condition the interpreter evaluates, including short-circuit AND.
private def selected (p : Expr s c flag) : Check s c → Check s c → Check s c
  | none, none => none
  | yes, no => some (.choose p (yes.getD (.lit true)) (no.getD (.lit true)))

/-- Every evaluated intermediate must fit, even when a later operation would cancel it. -/
def expression : Expr s c k → Check s c
  | .scaleBy a n => all (expression a) (some (fits (.scaleBy a n)))
  | .add a b => all (all (expression a) (expression b)) (some (fits (.add a b)))
  | .sub a b => all (all (expression a) (expression b)) (some (fits (.sub a b)))
  | .le a b | .eq a b | .cons a b | .put _ a b => all (expression a) (expression b)
  | .get _ a => expression a
  | .both a b => all (expression a) (selected a (expression b) none)
  | .choose p a b => all (expression p) (selected p (expression a) (expression b))
  | .lit _ | .left _ | .right _ | .snapshot => none

private def emission : {e : Events} → e.Term s c → Check s c
  | .plain _, v => expression v
  | .named _, v => expression v.payload

private def body : Body s c e o → Check s c
  | .set _ v rest => all (expression v) (body rest)
  | .emit v rest => all (emission (e := e) v) (body rest)
  | .branch p a b => all (expression p) (selected p (body a) (body b))
  | .ret v => expression v

/-- Guards stop at the first rejection. All evaluated expressions read the same snapshot. -/
def safety (t : Cohesive.Transition s c e o) : Option (Expr s c flag) :=
  t.guards.foldr (fun (p, r) rest => all (expression p) (selected p rest (expression r)))
    (body t.body)

end Cohesive.Portable.Arithmetic
