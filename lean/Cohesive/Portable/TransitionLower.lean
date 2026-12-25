import Cohesive.Portable.Arithmetic
import Cohesive.Portable.TransitionIR

/-!
# Lowering and admission for the portable transition profile

This pass resolves paths and contracts without invoking a solver or encoder.
It also checks literal ranges, enum conflicts, key immutability and the text
length obligations outside the SMT abstraction.
-/
namespace Cohesive.Portable

namespace IR

/-- Resolve either external identity or two distinct text selectors. -/
def subjectOf : Binding s → Lower Subject
  | .external id => do
    if id.isEmpty then throw "empty entity identity"
    return .external id
  | .declared root _ => do
    if root.revision >= 2^53 then throw s!"invalid entity revision '{root.id}@{root.revision}'"
    return .declared ⟨root.id, root.revision⟩ (← direct root.identity) (← direct root.partition)

end IR

namespace IR.Transition

private def term (expr : Expr s c (.scalar k)) : Lower (Term k) :=
  Expression.lower (fun p => Selection.left <$> direct p)
    (fun p => Selection.right <$> direct p) useEnum expr

/-- An invariant can read only the original observation. -/
def invariant (test : Expr s .nil flag) : Lower (Expression String .flag) := do
  if (Arithmetic.expression test).isSome then throw "invariant: arithmetic requires a transition"
  Expression.lower (fun p => direct p) (fun _ => throw "invalid invariant binding") useEnum test

private def rule (r : InputRule c) : Lower Rule := do
  let (name, test) ← (match r.check with
    | .predicate p test => do
      if (Arithmetic.expression test).isSome then throw s!"{r.code}: arithmetic requires a transition"
      let value ← Expression.lower (fun _ => throw "invalid validation binding")
        (fun path => direct path) useEnum test
      pure (← direct p, .predicate value)
    | .length p lo hi _ => do pure (← direct p, .length lo hi)
    | .count p lo hi _ => do pure (← direct p, .count lo hi) : Lower (String × Check))
  return ⟨name, test, r.code, r.message⟩

/-- Resolve a default once for the command reader and the portable definition. -/
def lowerDefault : InputDefault c → Lower Default
  | .missing (k := k) p v => do return ⟨← direct p, .missing, k, v⟩
  | .nullValue (k := k) p v => do return ⟨← direct p, .nullValue, k, v⟩

/-- Lower a flat record in declaration order for events, interactions or imports. -/
def recordFields : {shape : Shape} → Expr s c (object shape) → Lower (Projection Column shape)
  | .nil, .lit _ => pure .nil
  | .field _ (.scalar _) _, .cons v rest => do return .cons (.scalar (← term v)) (← recordFields rest)
  | _, _ => throw "expected a flat projected record"

-- SMT treats text as abstract atoms. Check every assignment, including both
-- arms of a branch, before claiming preservation of a UTF-16 length bound.
private def lengthBounds (s : Schema) (name : String) : Option (Nat × Nat) :=
  s.fields.findSome? fun f => do
    guard (f.path.directName == some name)
    let .length lo hi _ := f.spec.bounds | none
    return (lo, hi)

private def textSource (s c : Schema) : {k : Scalar} → Term k → Option (Nat × Nat)
  | .text, .field (.left name) => lengthBounds s name
  | .text, .field (.right name) => lengthBounds c name
  | .text, .lit value => some (utf16Length value, utf16Length value)
  | _, _ => none

private def write (s c : Schema) (owner : Subject) (name : String)
    (k : Scalar) (v : Term k) : Lower Write := do
  if let .declared root key partition := owner then
    if name == key || name == partition then throw s!"{root.id}: cannot write key field '{name}'"
  if let some (lo, hi) := lengthBounds s name then
    unless (textSource s c v).any (fun (a, b) => lo ≤ a && b ≤ hi) do
      throw s!"{name}: cannot establish text length preservation for this assignment"
  return ⟨name, k, v⟩

private def body (s c : Schema) (owner : Subject)
    (emit : Events.Term s.shape c.shape e → Lower (Emission out))
    (exit : Expr s.shape c.shape o → Lower (Outcome out)) :
    Cohesive.Body s.shape c.shape e o → Lower (Body out)
  | .set (k := .scalar k) p v rest => do
    let w ← write s c owner (← direct p) k (← term v)
    return .set w (← body s c owner emit exit rest)
  | .set .. => throw "expected scalar assignment"
  | .emit v rest => do return .emit (← emit v) (← body s c owner emit exit rest)
  | .branch p a b => do
    return .branch (← term p) (← body s c owner emit exit a) (← body s c owner emit exit b)
  | .ret v => do return .ret (← exit v)

private def build (s c : Schema) (owner : Subject) (input : InputContract c)
    (action : Cohesive.Transition s.shape c.shape e o) (out : Outputs)
    (emit : Events.Term s.shape c.shape e → Lower (Emission out))
    (exit : Expr s.shape c.shape o → Lower (Outcome out)) : Lower Definition := do
  let guards ← action.guards.mapM fun (p, r) => do pure (← term p, ← exit r)
  let program ← body s c owner emit exit action.body
  let observation ← schemaDefinition s
  let command ← schemaDefinition c true
  let _ ← ofExcept (observation.register {} >>= command.register)
  return ⟨⟨owner, observation⟩, command, ← input.defaults.mapM lowerDefault, ← input.rules.mapM rule,
    out, guards, program⟩

private def action (s c : Schema) (owner : Subject) (input : InputContract c) :
    {e : Events} → {o : Contract} → Cohesive.Transition s.shape c.shape e o → Lower Definition
  | .plain (.scalar .text), .scalar .text, t =>
    build s c owner input t .text (fun v => Emission.text <$> term v) fun
      | .lit value => pure (.text value)
      | _ => throw "portable transitions require literal outcomes"
  | .plain (.object event), .scalar (.enumeration result), t => do
    admit false event
    useEnum result
    build s c owner input t (.closed (.plain (object event)) result) (fun v => Emission.record <$> recordFields v) fun
      | .lit value => pure (.closed value)
      | _ => throw "portable transitions require literal outcomes"
  | .named es, .scalar (.enumeration result), t => do
    unless (es.map (·.id)).Nodup do throw "duplicate event contract ID"
    for spec in es do admit false spec.fields
    useEnum result
    build s c owner input t (.closed (.named es) result)
      (fun v => do return .named ⟨v.contract, ← recordFields v.payload, v.declared⟩) fun
        | .lit value => pure (.closed value)
        | _ => throw "portable transitions require literal outcomes"
  | _, _, _ => throw "expected a record event and closed outcome, or text outputs"

/-- Resolve the entire command, including declarations never reached at run
time. Entity references and seeds belong to the enclosing entity module. -/
def lower {s c : Schema} (binding : Binding s) (input : InputContract c)
    (t : Cohesive.Transition s.shape c.shape e o) : Lower Definition := do
  action s c (← subjectOf binding) input t

end IR.Transition

/-- Resolve a command in the enum catalog of its enclosing module. -/
def Command.lowerIn {s : Schema} {root : Binding s} (op : Command root cmd event result) :
    IR.Lower IR.Transition.Document := do
  let definition ← IR.Transition.lower root op.input op.action
  return ⟨⟨op.id, op.revision⟩, op.source, definition⟩

/-- Inspect a command's portable IR without a route, entity seeds or SMT.
Application export additionally verifies the owning module's invariant. -/
def Command.lower {s : Schema} {root : Binding s} (op : Command root cmd event result) :
    Except String IR.Transition.Document := do
  return (← op.lowerIn.run {}).1

end Cohesive.Portable
