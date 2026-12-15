import Cohesive.Portable.Arithmetic
import Cohesive.Portable.TransitionIR

/-!
# Lowering and admission for the portable transition profile

This pass resolves paths and contracts without invoking a solver or encoder.
It also checks literal ranges, enum conflicts, key immutability and the text
length obligations outside the SMT abstraction.
-/
namespace Cohesive.Portable

/-- All uses of a refinement ID in one application must agree on its exact
revision, bounds and diagnostic, including uses across different operations. -/
def registerRefinements (catalog : Std.TreeMap String Refinement) (s : Schema) :
    Except String (Std.TreeMap String Refinement) := do
  let mut specs := catalog
  for field in s.fields do
    let r := field.spec
    if let some prev := specs[r.id]? then
      unless prev = r do throw s!"conflicting definitions for refinement '{r.id}'"
    specs := specs.insert r.id r
  return specs

namespace IR

/-- Exact enum dependencies, collected while resolving fields and constants. -/
abbrev Lower := StateT (Std.TreeMap String EnumSchema) (Except String)

/-- Each artifact binds a schema ID to one exact revision and definition. -/
def registerEnum (e : EnumSchema) : Lower String := do
  if let some other := (← get)[e.id]? then
    unless other = e do throw s!"conflicting definitions for enum '{e.id}'"
  else
    modify (·.insert e.id e)
  return e.id

/-- Register a literal's enum even if it appears only inside an expression. -/
def useEnum (e : EnumSchema) : Lower Unit := discard (registerEnum e)

/-- Resolve a selector in the flat executable profile. -/
def direct (p : Path s k) : Lower String := do
  let some name := p.directName | throw "nested paths are unsupported"
  return name

/-- Walk the same layout for admission and encoding. The visitor decides what
to collect. Lists can only occur at the top of a command. -/
def layout (scalar : Scalar → Lower α) (items : List (String × α) → α)
    (allowLists : Bool) : Shape → Lower (List (String × α))
  | .nil => pure []
  | .field name (.scalar k) rest => do
    return (name, ← scalar k) :: (← layout scalar items allowLists rest)
  | .field name (.collection item) rest => do
    unless allowLists do throw s!"{name}: collections supported only on root command fields"
    let kind := items (← layout scalar items false item)
    return (name, kind) :: (← layout scalar items true rest)
  | .field name (.optional _) _ => throw s!"{name}: optional records require query runtime support"
  | .field name _ _ => throw s!"{name}: unsupported object field"

private def admit (allowLists : Bool) (s : Shape) : Lower Unit := do
  let scalar : Scalar → Lower Unit := fun k => do
    if let .enumeration e := k then useEnum e
  discard (layout scalar (fun _ => ()) allowLists s)

namespace Transition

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

private def eventFields : {shape : Shape} → Expr s c (object shape) → Lower (Projection Column shape)
  | .nil, .lit _ => pure .nil
  | .field _ (.scalar _) _, .cons v rest => do return .cons (.scalar (← term v)) (← eventFields rest)
  | _, _ => throw "expected a flat event record"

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
    (emit : Expr s.shape c.shape e → Lower (Emission out))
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
    (emit : Expr s.shape c.shape e → Lower (Emission out))
    (exit : Expr s.shape c.shape o → Lower (Outcome out)) : Lower Definition := do
  let guards ← action.guards.mapM fun (p, r) => do pure (← term p, ← exit r)
  let program ← body s c owner emit exit action.body
  return ⟨owner, s, c, ← input.defaults.mapM lowerDefault, ← input.rules.mapM rule, out, guards, program⟩

private def action (s c : Schema) (owner : Subject) (input : InputContract c) :
    {e o : Contract} → Cohesive.Transition s.shape c.shape e o → Lower Definition
  | .scalar .text, .scalar .text, t =>
    build s c owner input t .text (fun v => Emission.text <$> term v) fun
      | .lit value => pure (.text value)
      | _ => throw "portable transitions require literal outcomes"
  | .object event, .scalar (.enumeration result), t => do
    admit false event
    useEnum result
    build s c owner input t (.closed event result) (fun v => Emission.record <$> eventFields v) fun
      | .lit value => pure (.closed value)
      | _ => throw "portable transitions require literal outcomes"
  | _, _, _ => throw "expected a record event and closed outcome, or text outputs"

/-- Resolve the entire command, including declarations never reached at run
time. Entity references and seeds belong to the enclosing entity module. -/
def lower {s c : Schema} (binding : Binding s) (input : InputContract c)
    (t : Cohesive.Transition s.shape c.shape e o) : Lower Definition := do
  admit false s.shape
  admit true c.shape
  let catalog ← ofExcept (registerRefinements {} s)
  let _ ← ofExcept (registerRefinements catalog c)
  unless s.fields.all (·.path.directName.isSome) && c.fields.all (·.path.directName.isSome) do
    throw "nested paths are unsupported"
  let owner ← (match binding with
    | .external id => pure (.external id)
    | .declared root _ => do
      return .declared ⟨root.id, root.revision⟩ (← direct root.identity) (← direct root.partition)
    : Lower Subject)
  action s c owner input t

end Transition
end IR

/-- Inspect a command's portable IR without a route, entity seeds or SMT.
Application export additionally verifies the owning module's invariant. -/
def Command.lower {s : Schema} {root : Binding s} (op : Command root cmd event result) :
    Except String IR.Transition.Document := do
  let (definition, _) ← (IR.Transition.lower root op.input op.action).run {}
  return ⟨⟨op.id, op.revision⟩, op.source, definition⟩

end Cohesive.Portable
