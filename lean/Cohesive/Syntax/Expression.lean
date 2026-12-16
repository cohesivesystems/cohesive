import Lean
import Cohesive.Model.Core

namespace Cohesive.ExpressionSyntax
open Lean Elab Term Meta

-- Resolve each segment against the shape in the expected Path type. Only
-- ordinary Path constructors survive elaboration, including for nested writes.
private def findField (s : Lean.Expr) (field : String) : TermElabM (Term × Lean.Expr) := do
  let mut cursor := s
  let mut found := none
  let mut depth := 0
  while true do
    let node ← whnf cursor
    if node.isAppOf ``Shape.nil then break
    unless node.isAppOfArity ``Shape.field 3 do
      throwError "field lookup requires a concrete shape"
    let #[name, k, rest] := node.getAppArgs | unreachable!
    let .lit (.strVal key) ← whnf name | throwError "expected a literal field name"
    if key == field then
      if found.isSome then throwError "ambiguous field '{field}'"
      found := some (depth, k)
    depth := depth + 1
    cursor := rest
  let some (index, k) := found | throwError "unknown field '{field}'"
  let mut p ← `(Path.here)
  for _ in [:index] do p ← `(Path.next $p)
  return (p, k)

/-- Resolve a dotted field name against the expected `Path` type. -/
scoped elab "path% " id:ident : term <= expected => withRef id do
  let ty ← instantiateMVars expected
  unless ty.isAppOfArity ``Path 2 do throwError "expected a typed Cohesive path"
  -- A path denotes portable field labels. Its lexical receiver, if any,
  -- has already been separated by splitField and retains its scopes.
  let first :: rest := id.getId.eraseMacroScopes.components | unreachable!
  let (p, k) ← findField ty.getAppArgs[0]! first.toString
  let mut result := p
  let mut contract := k
  for segment in rest do
    let obj ← whnf contract
    if obj.isAppOfArity ``Contract.collection 1 then
      throwErrorAt id "cannot select '{segment}' directly from a collection"
    if obj.isAppOfArity ``Contract.optional 1 then
      throwErrorAt id "cannot select '{segment}' directly from an optional record"
    unless obj.isAppOfArity ``Contract.object 1 do
      throwErrorAt id "cannot select '{segment}' from a scalar"
    let (child, next) ← findField obj.appArg! segment.toString
    result ← `(Path.down $result $child)
    contract := next
  elabTermEnsuringType result expected

/-- Expression grammar shared across declarations. The enclosing construct supplies the binding names. -/
declare_syntax_cat cohesiveExpr
/-- Named expressions in the order required by the target record. -/
declare_syntax_cat projectionFields
/-- Assign an expression to each output field, for example `{ sku := entity.sku }`. -/
syntax "{" (ident ":=" cohesiveExpr),* "}" : projectionFields
/-- Build an object expression from a projection, including a record event. -/
syntax projectionFields : cohesiveExpr
/-- A bare Lean value such as `maxStock`, or a field path such as `cmd.quantity`. -/
syntax ident : cohesiveExpr
/-- Resolve `.member` by semantic ID in the expected enum. -/
syntax "." ident : cohesiveExpr
/-- A text literal. Use `.member` when an enum case is expected. -/
syntax str : cohesiveExpr
/-- Nonnegative integer literal, interpreted in Lean as `Int`. -/
syntax num : cohesiveExpr
/-- Negative integer literal. Subtraction has its own binary form. -/
syntax "-" num : cohesiveExpr
/-- The Boolean constant that admits an unconditional guard. -/
syntax &"true" : cohesiveExpr
/-- The Boolean constant that rejects an unconditional guard. -/
syntax &"false" : cohesiveExpr
/-- Group an expression to override the default precedence. -/
syntax "(" cohesiveExpr ")" : cohesiveExpr
/-- Embed a Lean value with `lit(...)` or an existing typed expression with `expr(...)`. -/
syntax ident "(" term ")" : cohesiveExpr
/-- Add integer operands. Portable execution requires a safe intermediate result. -/
syntax:65 cohesiveExpr:65 " + " cohesiveExpr:66 : cohesiveExpr
/-- Subtract the right operand from the left. The result can be negative. -/
syntax:65 cohesiveExpr:65 " - " cohesiveExpr:66 : cohesiveExpr
/-- Short-circuit OR lowers to a choice whose true branch skips the second operand. -/
syntax:30 cohesiveExpr:31 " || " cohesiveExpr:30 : cohesiveExpr
/-- Compare equal-typed scalars, including cases of a single enum. -/
syntax:50 cohesiveExpr:51 " == " cohesiveExpr:51 : cohesiveExpr
/-- Compare integers using an inclusive upper bound. -/
syntax:50 cohesiveExpr:51 " <= " cohesiveExpr:51 : cohesiveExpr
/-- Short-circuit AND evaluates the second operand only if the first is true. -/
syntax:35 cohesiveExpr:36 " && " cohesiveExpr:35 : cohesiveExpr

/-- Infer the portable scalar from the Lean value, even on the left of equality
where there may be no expected contract yet. The elaborated term is a literal. -/
scoped elab "scalarLit% " v:term:max : term => withRef v do
  let value ← elabTerm v none
  let ty ← whnf (← inferType value)
  let (kind, arg) ←
    if ty.isConstOf ``Int then pure (Lean.mkConst ``integer, value)
    else if ty.isConstOf ``Nat then pure (Lean.mkConst ``integer, ← mkAppM ``Int.ofNat #[value])
    else if ty.isConstOf ``Bool then pure (Lean.mkConst ``flag, value)
    else if ty.isConstOf ``String then pure (Lean.mkConst ``text, value)
    else if ty.isAppOfArity ``Case 1 then pure (mkApp (Lean.mkConst ``enumeration) ty.appArg!, value)
    else throwError "expected a scalar constant, got {ty}"
  -- The enclosing transition, workflow or query supplies both row shapes.
  let shape := Lean.mkConst ``Shape
  return mkApp4 (Lean.mkConst ``Cohesive.Expr.lit) (← mkFreshExprMVar shape)
    (← mkFreshExprMVar shape) kind arg

/-- Lower an expression using the enclosing DSL's field resolution rule. -/
partial def lowerWith (resolve : Ident → MacroM Term) (e : TSyntax `cohesiveExpr) :
    MacroM Term := withRef e do
  let go := lowerWith resolve
  match e with
  | `(cohesiveExpr| { $[$names:ident := $values:cohesiveExpr],* }) => do
    let mut result ← `(Expr.lit (k := object .nil) ())
    for (name, value) in (names.zip values).reverse do
      result ← `(Expr.cons (name := $(quote name.getId.eraseMacroScopes.toString)) $(← go value) $result)
    return result
  | `(cohesiveExpr| .$id:ident) =>
    `(Expr.lit (k := enumeration _) (EnumSchema.member _ $(quote id.getId.eraseMacroScopes.toString)))
  | `(cohesiveExpr| true) => `(Expr.lit (k := flag) true)
  | `(cohesiveExpr| false) => `(Expr.lit (k := flag) false)
  | `(cohesiveExpr| $v:str) => `(Expr.lit (k := text) $v)
  | `(cohesiveExpr| - $v:num) => `(Expr.lit (k := integer) (-$v))
  | `(cohesiveExpr| $v:num) => `(Expr.lit (k := integer) $v)
  | `(cohesiveExpr| $fn:ident($v:term)) =>
    match fn.getId.eraseMacroScopes with
    | `lit => `(scalarLit% ($v))
    | `expr => pure v
    | _ => Macro.throwErrorAt fn "expected lit(...) or expr(...)"
  | `(cohesiveExpr| ($v:cohesiveExpr)) => go v
  | `(cohesiveExpr| $id:ident) =>
    if id.getId.eraseMacroScopes.isAtomic then `(scalarLit% $id) else resolve id
  | `(cohesiveExpr| $a:cohesiveExpr + $b:cohesiveExpr) => `(Expr.add $(← go a) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr - $b:cohesiveExpr) => `(Expr.sub $(← go a) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr || $b:cohesiveExpr) => `(Expr.choose $(← go a) (.lit true) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr == $b:cohesiveExpr) => `(Expr.eq $(← go a) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr <= $b:cohesiveExpr) => `(Expr.le $(← go a) $(← go b))
  | `(cohesiveExpr| $a:cohesiveExpr && $b:cohesiveExpr) => `(Expr.both $(← go a) $(← go b))
  | _ => Macro.throwUnsupported

/-- Separate a lexical receiver from its portable path. Scope marks belong
to the variable even when an enclosing macro generated the whole access. -/
def splitField (id : Ident) (expected : String) : MacroM (Ident × Ident) := do
  let scopes := extractMacroScopes id.getId
  let root :: fields@(_ :: _) := scopes.name.components
    | Macro.throwErrorAt id expected
  return (mkIdentFrom id { scopes with name := root }.review,
          mkIdentFrom id (fields.foldl Name.append .anonymous))

/-- Resolve the fixed left and optional right roots of a two-input expression. -/
def lower (left : String) (right : Option String) (e : TSyntax `cohesiveExpr) :
    MacroM Term :=
  lowerWith (fun id => withRef id do
    let expected := match right with
      | some r => s!"expected {left}.field or {r}.field"
      | none => s!"expected {left}.field"
    let (receiver, p) ← splitField id expected
    let root := receiver.getId.eraseMacroScopes.toString
    if root == left then `(Expr.left (path% $p))
    else if some root == right then `(Expr.right (path% $p))
    else Macro.throwErrorAt id expected) e

end Cohesive.ExpressionSyntax
