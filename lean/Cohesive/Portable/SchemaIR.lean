import Cohesive.Portable.IR

/-!
# Checked portable schemas

The ordered shape remains the type of records and expressions. A resolved
refinement retains its full versioned contract and its direct field name.
Unlike the authoring path, that name is independent of the Lean tuple layout.
-/
namespace Cohesive.Portable.IR

/-- A shared refinement applied to one direct field of its base type. -/
structure Constraint where
  /-- Stable field name, resolved from the author's typed path. -/
  name : String
  /-- Exact bounds, diagnostic and revision of the named refinement. -/
  spec : Refinement
  deriving BEq

/-- A checked record contract shared by entities, transitions and workflows. -/
structure SchemaDefinition where
  /-- Ordered contracts including exact enum declarations. -/
  shape : Shape
  /-- Constraints in increasing field order, at most one per field. -/
  fields : List Constraint
  deriving BEq

/-- One definition per refinement ID across all contracts in a link scope. -/
def SchemaDefinition.register (s : SchemaDefinition) (catalog : Std.TreeMap String Refinement) :
    Except String (Std.TreeMap String Refinement) := do
  let mut specs := catalog
  for field in s.fields do
    let r := field.spec
    if let some prev := specs[r.id]? then
      unless prev = r do throw s!"conflicting definitions for refinement '{r.id}'"
    else
      specs := specs.insert r.id r
  return specs

/-- Exact enum dependencies, collected while resolving fields and constants. -/
abbrev Lower := StateT (Std.TreeMap String EnumSchema) (Except String)

/-- Each artifact binds a schema ID to one exact revision and definition. -/
def registerEnum (e : EnumSchema) : Lower String := do
  if let some other := (← get)[e.id]? then
    unless other = e do throw s!"conflicting definitions for enum '{e.id}'"
  else
    if e.revision >= 2^64 then throw s!"{e.id}: enum revision exceeds u64"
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
  | .field name (.nullable _) _ => throw s!"{name}: nullable scalars require a rooted projection"
  | .field name (.optional _) _ => throw s!"{name}: optional records require query runtime support"
  | .field name _ _ => throw s!"{name}: unsupported object field"

private def names : Shape → Std.TreeSet String → Lower Unit
  | .nil, _ => pure ()
  | .field name kind rest, seen => do
    if name.isEmpty || seen.contains name then throw s!"empty or duplicate field '{name}'"
    match kind with
    | .collection item | .object item | .optional item => names item {}
    | .scalar _ | .nullable _ => pure ()
    names rest (seen.insert name)

/-- Require unambiguous paths at every level, including intermediate query rows. -/
def checkNames (s : Shape) : Lower Unit := names s {}

/-- Validate a layout and collect all enum dependencies without encoding. -/
def admit (allowLists : Bool) (s : Shape) : Lower Unit := do
  checkNames s
  let scalar : Scalar → Lower Unit := fun k => do
    if let .enumeration e := k then useEnum e
  discard (layout scalar (fun _ => ()) allowLists s)

/-- Resolve schema paths before any transport projection. The current reader
uses signed 64-bit integers, unsigned 32-bit lengths and unsigned 64-bit revisions. -/
private def constraints (s : Schema) : Except String (List Constraint) := do
  let mut remaining := s.shape.names
  let mut resolved := #[]
  for f in s.fields do
    let some name := f.path.directName | throw "nested paths are unsupported"
    let _ :: rest := remaining.dropWhile (· != name)
      | throw s!"{name}: unordered or duplicate refinement binding"
    remaining := rest
    let r := f.spec
    if r.revision >= 2^64 then throw s!"{r.id}: refinement revision exceeds u64"
    match r.bounds with
    | .range lo hi _ =>
      if lo < Int64.minValue.toInt || hi > Int64.maxValue.toInt then
        throw s!"{r.id}: refinement exceeds signed 64-bit range"
    | .length _ hi _ =>
      if hi >= 2^32 then throw s!"{r.id}: refinement length exceeds u32"
    resolved := resolved.push (⟨name, r⟩ : Constraint)
  return resolved.toList

/-- Check the complete contract and retain the source shape index while
building dependent records such as seeds and creation templates. -/
def checkedFields (s : Schema) (allowLists : Bool := false) : Lower (List Constraint) := do
  admit allowLists s.shape
  let fields ← ofExcept (constraints s)
  let _ ← ofExcept ((⟨s.shape, fields⟩ : SchemaDefinition).register {})
  return fields

/-- Lower one schema independently, checking shape, field bindings and catalog conflicts. -/
def schemaDefinition (s : Schema) (allowLists : Bool := false) : Lower SchemaDefinition := do
  return ⟨s.shape, ← checkedFields s allowLists⟩

mutual
  /-- Compare typed constants under one exact contract, including collection order. -/
  def sameValue : (k : Contract) → Value k → Value k → Bool
    | .scalar k, a, b => k.equal a b
    | .object s, a, b => sameRecord s a b
    | .nullable k, some a, some b => k.equal a b
    | .nullable _, none, none => true
    | .nullable _, _, _ => false
    | .optional _, none, none => true
    | .optional s, some a, some b => sameRecord s a b
    | .optional _, _, _ => false
    | .collection s, a, b => List.isEqv a b (sameRecord s)

  /-- Compare records in field order without serializing either side. -/
  def sameRecord : (s : Shape) → Record s → Record s → Bool
    | .nil, _, _ => true
    | .field _ k rest, a, b => sameValue k a.1 b.1 && sameRecord rest a.2 b.2
end

end Cohesive.Portable.IR

/-- Inspect a standalone portable row schema without a solver or a codec. -/
def Cohesive.Schema.lower (s : Cohesive.Schema) : Except String Cohesive.Portable.IR.SchemaDefinition := do
  return (← (Cohesive.Portable.IR.schemaDefinition s).run {}).1
