import Cohesive.Transitions.Symbolic

namespace Cohesive.SMT

-- Objects are products of scalar terms, with no solver-side object axioms.
mutual
  private abbrev Term : Contract → Type
    | .scalar _ => String
    | .object s => Fields s
    -- Scalar predicates cannot inspect collections or optional records.
    -- Revisit this erasure before adding observers to Expr.
    | .collection _ | .nullable _ | .optional _ => Unit
  private abbrev Fields : Shape → Type
    | .nil => Unit
    | .field _ k rest => Term k × Fields rest
end

private def select : Path s k → Fields s → Term k
  | .here, r => r.1
  | .next p, r => select p r.2
  | .down p q, r => select q (select p r)

private def update : Path s k → Term k → Fields s → Fields s
  | .here, v, r => (v, r.2)
  | .next p, v, r => (r.1, update p v r.2)
  | .down p q, v, r => update p (update q v (select p r)) r

private structure Context where
  vars : Array (String × Scalar) := #[]
  strings : Array String := #[]

private abbrev Build := StateM Context

-- Text supports only equality. Intern literals into an infinite integer sort.
private def literal : (k : Scalar) → k.Val → Build String
  | .flag, b => pure (toString b)
  | .integer, n => pure (if n < 0 then s!"(- {n.natAbs})" else toString n)
  | .enumeration _, c => pure (toString c.index.val)
  | .text, v => do
    let ctx ← get
    let i := ctx.strings.idxOf v
    if i == ctx.strings.size then set { ctx with strings := ctx.strings.push v }
    return toString i

mutual
  private def terms : (k : Contract) → Option (Value k) → Build (Term k)
    | .object s, v => fields s v
    | .collection _, _ | .nullable _, _ | .optional _, _ => pure ()
    | .scalar k, some v => literal k v
    | .scalar k, none => do
      let ctx ← get
      let name := s!"v{ctx.vars.size}"
      set { ctx with vars := ctx.vars.push (name, k) }
      return name
  private def fields : (s : Shape) → Option (Record s) → Build (Fields s)
    | .nil, _ => pure ()
    | .field _ k tail, r => do
      return (← terms k (r.map Prod.fst), ← fields tail (r.map Prod.snd))
end

private def compile (x : Fields s) (y : Fields c) : Expr s c k → Build (Term k)
  | .lit v => terms _ (some v)
  | .left p => pure (select p x)
  | .right p => pure (select p y)
  | .cons a b => do return (← compile x y a, ← compile x y b)
  | .snapshot => pure x
  | .get p a => do return select p (← compile x y a)
  | .put p v a => do return update p (← compile x y v) (← compile x y a)
  | .eq a b => do return s!"(= {← compile x y a} {← compile x y b})"
  | .both a b => do return s!"(and {← compile x y a} {← compile x y b})"
  | .le a b => do return s!"(<= {← compile x y a} {← compile x y b})"
  | .scaleBy a n => do return s!"(* {← compile x y a} {n})"
  | .add a b => do return s!"(+ {← compile x y a} {← compile x y b})"
  | .sub a b => do return s!"(- {← compile x y a} {← compile x y b})"
  | .choose p a b => do return s!"(ite {← compile x y p} {← compile x y a} {← compile x y b})"

private def query (formula : Expr s c flag) : Build (Fields s × Fields c × String) := do
  let x ← fields s none
  let y ← fields c none
  let term ← compile x y formula
  let decls := (← get).vars.toList.map fun (name, k) =>
    let decl := s!"(declare-const {name} {if k == .flag then "Bool" else "Int"})"
    match k with
    | .enumeration e => decl ++ s!"\n(assert (and (<= 0 {name}) (< {name} {e.cases.length})))"
    | _ => decl
  return (x, y, String.intercalate "\n" (["(set-logic QF_LIA)", "(set-option :timeout 5000)"] ++
    decls ++ [s!"(assert {term})", "(check-sat)", ""]))

/-- Standalone solver input for inspection or reproduction. -/
def script (formula : Expr s c flag) : String := ((query formula).run {}).1.2.2

private abbrev Model := Std.HashMap String String

-- Z3 get-value in declaration order, restricted to Boolean and integer atoms.
private def parse (ctx : Context) (output : String) : Except String Model := do
  let tokens := ((output.replace "(" " ( ").replace ")" " ) ").splitToList
    Char.isWhitespace |>.filter (· != "")
  let "(" :: rest := tokens | throw "expected Z3 value list"
  let mut remaining := rest
  let mut model : Model := {}
  for (name, _) in ctx.vars do
    let (key, value, tail) ← match remaining with
      | "(" :: key :: "(" :: "-" :: n :: ")" :: ")" :: tail => pure (key, "-" ++ n, tail)
      | "(" :: key :: v :: ")" :: tail => pure (key, v, tail)
      | _ => throw s!"missing value for {name}"
    unless key == name do throw s!"expected {name}, got {key}"
    model := model.insert key value
    remaining := tail
  unless remaining == [")"] do throw "unexpected trailing model data"
  return model

private def requireValue (v : Option α) (reason : String) : Except String α :=
  match v with
  | some a => .ok a
  | none => .error reason

private def decodeScalar (ctx : Context) (atom : String) : (k : Scalar) → Except String k.Val
  | .flag => match atom with
    | "true" => .ok true
    | "false" => .ok false
    | _ => .error "invalid Boolean"
  | .integer => requireValue atom.toInt? "invalid integer"
  | .enumeration e => do
    let i ← requireValue atom.toNat? "invalid enum index"
    if h : i < e.cases.length then return ⟨⟨i, h⟩⟩
    throw s!"out-of-domain index for {e.id}"
  | .text => do
    let i ← requireValue atom.toInt? "invalid text index"
    if i ≥ 0 then
      if let some v := ctx.strings[i.toNat]? then return v
    -- Distinct fresh names longer than any literal cannot alias a literal.
    let len := ctx.strings.foldl (fun n v => max n v.length) 0
    return String.ofList (List.replicate (len + 1) 'x') ++ toString i

mutual
  private def value (ctx : Context) (m : Model) : (k : Contract) → Term k → Except String (Value k)
    | .object s, v => record ctx m s v
    | .collection _, _ => pure []
    | .nullable _, _ | .optional _, _ => pure none
    | .scalar k, name => do decodeScalar ctx (← requireValue m[name]? "missing assignment") k
  private def record (ctx : Context) (m : Model) : (s : Shape) → Fields s → Except String (Record s)
    | .nil, _ => pure ()
    | .field _ k tail, v => do return (← value ctx m k v.1, ← record ctx m tail v.2)
end

/-- Solver reports are distinct from a proof of inductiveness. -/
inductive Result (s c : Shape) where
  | unsat
  | unknown
  | counterexample (before : Record s) (command : Record c) (after : Record s)

/-- Reject spurious assignments by replaying the original transition. -/
def replay (t : Transition s c e o) (inv domain : Expr s c flag)
    (x : Record s) (y : Record c) : Except String (Result s c) := do
  unless domain.eval x y && inv.eval x y do throw "invalid initial assignment"
  let .ok a := t.decide x y | throw "assignment rejected by admission"
  if inv.eval a.after y then throw "assignment preserves invariant"
  return .counterexample x y a.after

-- Ask for values only after sat, in the same solver session. Closing stdin
-- ends the session even for unknown and unsat, where get-value is invalid.
private def solve (input : String) (ctx : Context) : IO (String × String) := do
  let (child, errors, status) ← do
    let (stdin, child) ← (← IO.Process.spawn {
      cmd := "z3", args := #["-in", "-smt2"],
      stdin := .piped, stdout := .piped, stderr := .piped }).takeStdin
    let errors ← IO.asTask child.stderr.readToEnd Task.Priority.dedicated
    stdin.putStr input
    stdin.flush
    let status := (← child.stdout.getLine).trimAscii.toString
    if status == "sat" && !ctx.vars.isEmpty then
      let names := String.intercalate " " (ctx.vars.toList.map Prod.fst)
      stdin.putStrLn s!"(get-value ({names}))"
      stdin.flush
    pure (child, errors, status)
  let values := (← child.stdout.readToEnd).trimAscii.toString
  let code ← child.wait
  let stderr ← IO.ofExcept errors.get
  unless code == 0 && stderr.isEmpty do
    throw (IO.userError s!"Z3 failed ({code}): {stderr}{status} {values}")
  if (status != "sat" || ctx.vars.isEmpty) && !values.isEmpty then
    throw (IO.userError s!"unexpected output after {status}: {values}")
  return (status, values)

/-- Reject contradictory input predicates before checking inductiveness. -/
def satisfiable (p : Expr s c flag) : IO Bool := do
  let ((_, _, input), ctx) := (query p).run {}
  let (status, _) ← solve input ctx
  match status with
  | "sat" => return true
  | "unsat" => return false
  | _ => throw (IO.userError s!"input satisfiability unresolved: {status}")

-- Reconstruct typed inputs once for every witness-producing query.
private def assignment (ctx : Context) (values : String) (x : Fields s) (y : Fields c) :
    IO (Record s × Record c) := do
  let m ← if ctx.vars.isEmpty then pure {} else IO.ofExcept (parse ctx values)
  return (← IO.ofExcept (record ctx m s x), ← IO.ofExcept (record ctx m c y))

/-- Find and replay a satisfying assignment. Only an unsatisfiable query returns none. -/
def witness (formula : Expr s c flag) : IO (Option (Record s × Record c)) := do
  let ((x, y, input), ctx) := (query formula).run {}
  let (status, values) ← solve input ctx
  match status with
  | "unsat" => return none
  | "sat" =>
    let (before, cmd) ← assignment ctx values x y
    unless formula.eval before cmd do throw (IO.userError "invalid solver witness")
    return some (before, cmd)
  | _ => throw (IO.userError s!"verification pending (Z3 {status})")

/-- Search for a one-step invariant violation under an optional input assumption.
Malformed responses and failed replays raise errors, never an unsat result. -/
def check (t : Transition s c e o) (inv : Expr s c flag)
    (domain : Expr s c flag := .lit true) : IO (Result s c) := do
  let ((x, y, input), ctx) := (query (t.violation inv domain)).run {}
  let (status, values) ← solve input ctx
  match status with
  | "unsat" => return .unsat
  | "unknown" => return .unknown
  | "sat" =>
    let (before, cmd) ← assignment ctx values x y
    IO.ofExcept (replay t inv domain before cmd)
  | other => throw (IO.userError s!"unexpected Z3 result: {other}")

end Cohesive.SMT
