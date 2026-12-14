import Cohesive.Portable.Arithmetic

/-!
# Lowering to the portable wire format

Resolve typed paths to names and register each enum once. Keep field, guard and event
order, but sort catalogs by stable ID. The receiver resolves names to slots in its own
layout. A construct without a portable interpretation must fail here or during target
admission. This pass performs no solver calls and produces no verification marker.
-/

namespace Cohesive.Portable
open Lean (Json toJson)

private abbrev Catalog := Std.TreeMap String EnumSchema
/-- Shared lowering state. Enum references in every part of a model use one catalog. -/
abbrev Wire.Lower := StateT Catalog (Except String)
open Wire

/-- Each artifact binds a schema ID to one exact revision and definition. -/
private def register (e : EnumSchema) : Lower String := do
  if let some other := (← get)[e.id]? then
    unless other = e do throw s!"conflicting definitions for enum '{e.id}'"
  else
    modify (·.insert e.id e)
  return e.id
private def node (tag : String) (arg : Json) := Json.mkObj [(tag, arg)]

/-- Encode a scalar contract, registering its exact enum when needed. -/
def Wire.scalarKind : Scalar → Lower Json
  | .flag => pure (Json.str "flag")
  | .integer => pure (Json.str "integer")
  | .text => pure (Json.str "text")
  | .enumeration e => do pure (node "enum" (.str (← register e)))

/-- Ordered field layout for entity, argument and command boundaries. -/
def Wire.fields (allowLists : Bool) : Shape → Lower (List (String × Json))
  | .nil => pure []
  | .field name (.scalar k) rest => do
    return (name, ← scalarKind k) :: (← fields allowLists rest)
  | .field name (.collection item) rest => do
    unless allowLists do throw s!"{name}: collections supported only on root command fields"
    let kind := node "collection" (toJson (← fields false item))
    return (name, kind) :: (← fields true rest)
  | .field name (.optional _) _ => throw s!"{name}: optional records require query runtime support"
  | .field name _ _ => throw s!"{name}: unsupported object field"

private def field (p : Path s k) : Lower String := do
  let some name := p.directName | throw "nested paths are unsupported"
  return name

private def literal : (k : Contract) → Value k → Lower Json
  | .scalar .flag, b => pure (node "lit" (.bool b))
  | .scalar .integer, n => do
    unless Int64.minValue.toInt ≤ n && n ≤ Int64.maxValue.toInt do
      throw s!"integer literal {n} exceeds signed 64-bit range"
    return node "lit" (toJson (n : Int))
  | .scalar .text, t => pure (node "lit" (.str t))
  | .scalar (.enumeration e), v => do return node "case" (.arr #[.str (← register e), .str v.id])
  | _, _ => throw "v1 requires scalar literals"

/-- Share expression tags and literal validation across interpreters. The caller
chooses direct field names or full path segments to match its target. -/
def Wire.expression (path : ∀ {s k}, Path s k → Lower Json) : Expr s c k → Lower Json
  | .lit v => literal _ v
  | .left p => do return node "entity" (← path p)
  | .right p => do return node "command" (← path p)
  | .eq a b => do return node "eq" (.arr #[← expression path a, ← expression path b])
  | .le a b => do return node "le" (.arr #[← expression path a, ← expression path b])
  | .both a b => do return node "both" (.arr #[← expression path a, ← expression path b])
  | .choose p a b => do return node "choose" (.arr #[← expression path p, ← expression path a, ← expression path b])
  | .add a b => do return node "add" (.arr #[← expression path a, ← expression path b])
  | .sub a b => do return node "sub" (.arr #[← expression path a, ← expression path b])
  | .cons .. | .snapshot | .get .. | .put .. => throw "unsupported object expression"

private def lowerExpr (e : Expr s c k) : Lower Json :=
  expression (fun p => Json.str <$> field p) e

/-- Typed request fields admitted by the local process interpreter. -/
def lowerWorkflowInput (input : Shape) : Except String Json := do
  let (layout, catalog) ← (fields false input).run {}
  unless catalog.isEmpty do throw "workflow enum input requires catalog support"
  return toJson layout

/-- The reserved row prefix cannot collide with a legal request field.
Only direct scalar columns are exposed. Nested collections need their own binding. -/
def workflowField (p : Path i k) : Option String :=
  match p with
  | .down parent child => do
    guard (k matches .scalar _)
    guard (parent.directName == some "$row")
    return "$row." ++ (← child.directName)
  | _ => p.directName

/-- Check a pure workflow choice using the existing expression encoding.
The request is the left binding. Arithmetic requires separate safety evidence. -/
def lowerWorkflowPredicate (p : Expr input .nil flag) : Except String Json := do
  if (Arithmetic.expression p).isSome then throw "workflow arithmetic requires overflow evidence"
  let (expr, catalog) ← (expression (fun path => do
    let some name := workflowField path | throw "unsupported workflow path"
    return .str name) p).run {}
  unless catalog.isEmpty do throw "workflow enum predicate requires catalog support"
  return expr

private def outcome : {k : Contract} → Expr s c k → Lower String
  | .scalar .text, .lit v => pure v
  | .scalar (.enumeration _), .lit v => pure v.id
  | _, _ => throw "portable transitions require literal outcomes"

private def eventFields : {k : Contract} → Expr s c k → Lower (List (String × Json))
  | .object .nil, .lit _ => pure []
  | .object (.field name _ _), .cons v rest => do
    return (name, ← lowerExpr v) :: (← eventFields rest)
  | _, _ => throw "expected a flat event record"

private def emission : {k : Contract} → Expr s c k → Lower Json
  | .object _, v => do return toJson (← eventFields v)
  | _, v => lowerExpr v

private def lowerBody : Body s c e o → Lower Json
  | .set p v rest => do return node "set" (.arr #[.str (← field p), ← lowerExpr v, ← lowerBody rest])
  | .emit v rest => do return node "emit" (.arr #[← emission v, ← lowerBody rest])
  | .branch p a b => do return node "branch" (.arr #[← lowerExpr p, ← lowerBody a, ← lowerBody b])
  | .ret v => do return node "ret" (.str (← outcome v))

private def outputs : Contract → Contract → Lower (List (String × Json))
  | .scalar .text, .scalar .text => pure []
  | .object event, .scalar (.enumeration schema) => do
    let spec := Json.mkObj [("event", toJson (← fields false event)),
      ("outcome", .str (← register schema))]
    return [("outputs", spec)]
  | _, _ => throw "expected a record event and closed outcome, or legacy text outputs"

/-- Encode stable case IDs in enum order. Wire spellings come from the enum. -/
def ClosedResponses.lower (table : ClosedResponses schema) : Json :=
  toJson (table.entries.map fun (c, n) => (c.id, n))

private def responseTable : (o : Contract) → Responses o → Json
  | .scalar .text, table => toJson table
  | .scalar (.enumeration _), table => table.lower
  | .scalar .integer, impossible | .scalar .flag, impossible
  | .object _, impossible | .optional _, impossible | .collection _, impossible => nomatch impossible

private def lowerRule (rule : InputRule c) : Lower Json := do
  let (name, test) ← match rule.check with
    | .predicate p test => do
      if (Arithmetic.expression test).isSome then throw s!"{rule.code}: arithmetic requires a transition"
      pure (← field p, node "predicate" (← lowerExpr test))
    | .length p lo hi _ => do pure (← field p, node "length" (toJson (lo, hi)))
    | .count p lo hi _ => do pure (← field p, node "count" (toJson (lo, hi)))
  return Json.mkObj [("field", .str name), ("test", test),
    ("code", .str rule.code), ("message", .str rule.message)]

private def defaultSpec (d : InputDefault c) : Lower (String × String × Json) :=
  match d with
    | .missing p v => do pure (← field p, "missing", encodeScalar _ v)
    | .nullValue p v => do pure (← field p, "null", encodeScalar _ v)

private def lowerDefault (d : InputDefault c) : Lower Json := do
  let (name, trigger, value) ← defaultSpec d
  return .arr #[.str name, .str trigger, value]

/-- Decode wire input to a total command before applying InputContract.validate. -/
def decodeCommand (contract : InputContract c) (raw : Json) : Except String (Record c.shape) := do
  let obj ← raw.getObj?
  let mut normalized := raw
  for d in contract.defaults do
    let ((name, trigger, value), _) ← (defaultSpec d).run {}
    if (trigger == "missing" && obj[name]?.isNone) ||
       (trigger == "null" && obj[name]? == some .null) then
      normalized := normalized.setObjVal! name value
  decode c.shape normalized

private def hasLists : Shape → Bool
  | .nil => false
  | .field _ (.collection _) _ => true
  | .field _ _ rest => hasLists rest

private def Binding.partitioned : Binding s → Bool
  | .external _ => false
  | .declared .. => true

private def closedOutcome : Contract → Bool
  | .scalar (.enumeration _) => true
  | _ => false

private def needsValidation (app : TransitionModel s c e o) : Bool :=
  (Arithmetic.safety app.action).isSome || closedOutcome o || app.entity.partitioned || !s.fields.isEmpty || !c.fields.isEmpty || hasLists c.shape || !app.input.rules.isEmpty || !app.input.defaults.isEmpty

private def lowerSpec (r : Refinement) : Json :=
  let bounds := match r.bounds with
    | .range lo hi _ => node "range" (toJson (lo, hi))
    | .length lo hi _ => node "length" (toJson (lo, hi))
  Json.mkObj [("id", .str r.id), ("revision", toJson r.revision), ("code", .str r.code),
    ("message", .str r.message), ("bounds", bounds)]

private def references (s : Schema) : Lower (List (String × String)) :=
  s.fields.mapM fun f => do pure (← field f.path, f.spec.id)

-- The IR stores each definition once. Bindings carry only the field and schema ID.
private def lowerRefinements (s c : Schema) : Lower Json := do
  let mut specs : Std.TreeMap String Refinement := {}
  for r in s.fields.map (·.spec) ++ c.fields.map (·.spec) do
    if let some prev := specs[r.id]? then
      unless prev = r do throw s!"conflicting definitions for refinement '{r.id}'"
    specs := specs.insert r.id r
  return Json.mkObj [("schemas", toJson (specs.toList.map (lowerSpec ·.2))),
    ("state", toJson (← references s)), ("command", toJson (← references c))]

-- Text equality uses abstract atoms in SMT. Check length preservation separately
-- for every write, including both arms of branches, before claiming verification.
private def lengthBounds (s : Schema) (name : String) : Lower (Option (Nat × Nat)) := do
  for f in s.fields do
    if let .length lo hi _ := f.spec.bounds then
      if (← field f.path) == name then return some (lo, hi)
  return none

private def textSource (s c : Schema) : {k : Contract} → Expr s.shape c.shape k →
    Lower (Option (Nat × Nat))
  | _, .left q => do lengthBounds s (← field q)
  | _, .right q => do lengthBounds c (← field q)
  | .scalar .text, .lit value =>
    let n := utf16Length value
    pure (some (n, n))
  | _, _ => pure none

private def checkWrites (s c : Schema) (binding : Binding s) : Body s.shape c.shape e o → Lower Unit
  | .set p v rest => do
    let name ← field p
    if let .declared root _ := binding then
      if p.directName == root.identity.directName || p.directName == root.partition.directName then
        throw s!"{root.id}: cannot write key field '{name}'"
    if let some (lo, hi) ← lengthBounds s name then
      let source ← textSource s c v
      unless source.any (fun (a,b) => lo ≤ a && b ≤ hi) do
        throw s!"{name}: cannot establish text length preservation for this assignment"
    checkWrites s c binding rest
  | .emit _ rest => checkWrites s c binding rest
  | .branch _ a b => checkWrites s c binding a *> checkWrites s c binding b
  | .ret _ => pure ()

/-- Exact entity identity, key selectors and scalar row layout. -/
def Wire.entitySpec (e : Entity s) : Lower Json := do
  return Json.mkObj [("id", .str e.id), ("revision", toJson e.revision),
    ("identity", .str (← field e.identity)), ("partition", .str (← field e.partition)),
    ("fields", toJson (← fields false s.shape))]

private def domain (root : Entity s) (refs : List (Reference root)) : Lower Json := do
  let mut entities : Std.TreeMap String Json := {}
  entities := entities.insert root.id (← entitySpec root)
  let mut links : Std.TreeMap String Json := {}
  for r in refs do
    let name ← field r.field
    let target := r.target
    unless r.targetSchema.fields.isEmpty do
      throw s!"{target.id}: refinements on reference targets are unsupported"
    let spec ← entitySpec target
    if let some previous := entities[target.id]? then
      unless previous == spec do throw s!"conflicting definitions for entity '{target.id}'"
    entities := entities.insert target.id spec
    if links.contains name then throw s!"duplicate reference on '{name}'"
    links := links.insert name (Json.mkObj [("field", .str name),
      ("target", .str target.id), ("revision", toJson target.revision)])
  return Json.mkObj [("entities", toJson (entities.toList.map Prod.snd)),
    ("references", toJson (links.toList.map Prod.snd))]

-- Store output names separately from source paths so a projection can rename a field.
-- Rust recovers the scalar type from the exact root revision when binding each slot.
private def columns : {t : Shape} → Projection (Path s) t → Lower (List (String × String))
  | .nil, .nil => pure []
  | .field name _ _, .cons p ps => do return (name, ← field p) :: (← columns ps)

/-- Lower the query independently of transport. Rebind its paths only against this root revision. -/
def IR.PointRead.lower {root : Entity s} (q : IR.PointRead root) : Except String Json := do
  let (cols, _) ← (columns q.project).run {}
  return Json.mkObj [("id", .str q.id), ("revision", toJson q.revision),
    ("target", .str root.id), ("targetRevision", toJson root.revision),
    ("columns", toJson cols)]

private def addRead (model : Json) : (b : Binding s) → Option b.Get → Lower Json
  | _, none => pure model
  | .external _, some impossible => nomatch impossible
  | .declared _ _, some get => do
    let query ← liftM get.query.lower
    return model.setObjVal! "pointRead" (Json.mkObj [
      ("query", query), ("partition", .str get.partition), ("path", .str get.path)])

private def addCollection (model : Json) (app : SingleOperation s c e o) : (b : Binding s) → (g : Option b.Get) →
    Option (b.Collection g) → Lower Json
  | _, _, none => pure model
  | .external _, _, some impossible => nomatch impossible
  | .declared .., none, some impossible => nomatch impossible
  | .declared root _, some _, some binding => do
    let op := binding.create
    unless app.safe op.initial do throw "unsafe collection initializer"
    if op.id == app.operation then throw "duplicate operation ID"
    unless c.shape.names.isEmpty && Get.validPath app.post.path do
      throw "collection command requires an empty shape and a fixed-scope path with one {id}"
    let create := binding.path.splitOn "/"
    let post := app.post.path.splitOn "/"
    if create.length == post.length && (create.zip post).all (fun (a, b) => a == b || b == "{id}") then
      throw "overlapping POST routes"
    return model.setObjVal! "collection" (Json.mkObj [
      ("path", .str binding.path), ("id", .str op.id), ("revision", toJson op.revision),
      ("target", .str root.id), ("targetRevision", toJson root.revision),
      ("initial", encode s.shape op.initial)])

private def application (app : TransitionModel s c e o) : Lower Json := do
  if (Arithmetic.expression app.invariant).isSome then throw "invariant: arithmetic requires a transition"
  if app.entity.partitioned || !s.fields.isEmpty then checkWrites s c app.entity app.action.body
  let state ← match app.entity with
    | .external _ => do pure ("state", toJson (← fields false s.shape))
    | .declared root refs => do
      pure ("domain", ← domain root refs)
  let guards ← app.action.guards.mapM fun (p, r) => do
    pure (Json.arr #[← lowerExpr p, .str (← outcome r)])
  let repository := match app.repository with
    | .atomicEntity => "atomicEntity"
    | .durableAtomicEntity => "durableAtomicEntity"
  let result ← outputs e o
  let model := Json.mkObj (result ++ [
    ("version", toJson 1), ("source", .str app.source), ("entity", .str app.entity.id),
    ("operation", .str app.operation), ("repository", .str repository),
    state, ("command", toJson (← fields true c.shape)),
    ("invariant", ← lowerExpr app.invariant), ("guards", toJson guards),
    ("body", ← lowerBody app.action.body),
    ("seeds", toJson ((app.seeds.map app.entity.seed).map fun (id, x) => (id, encode s.shape x)))])

  unless needsValidation app do return model
  let model := model.setObjVal! "validation" (Json.mkObj [
    ("defaults", toJson (← app.input.defaults.mapM lowerDefault)),
    ("rules", toJson (← app.input.rules.mapM lowerRule))])
  if s.fields.isEmpty && c.fields.isEmpty then return model
  return model.setObjVal! "refinements" (← lowerRefinements s c)

/-- Emit registered enums in stable ID order. -/
def Wire.enumCatalog (catalog : Catalog) : Json :=
  toJson (catalog.toList.map fun (_, e) =>
    Json.mkObj [("id", .str e.id), ("revision", toJson e.revision), ("cases", toJson e.cases)])

/-- Compare the full owning schema when linking projections and initializers.
Their compact wire encodings alone omit field types and refinements. -/
def lowerEntityContract (root : Entity s) : Except String Json := do
  let ((spec, refinements), catalog) ← (do
    pure (← entitySpec root, ← lowerRefinements s Shape.nil) : Lower (Json × Json)).run {}
  return Json.arr #[spec, refinements, enumCatalog catalog]

/-- Lower the executable transition and its state contract independently of
any transport. This step performs no solver calls. -/
def TransitionModel.lower (app : TransitionModel s c e o) : Except String Json := do
  let (model, catalog) ← (application app).run {}
  let version := if (Arithmetic.safety app.action).isSome then 7
    else if closedOutcome o then 6
    else if app.entity.partitioned then 5
    else if !s.fields.isEmpty || !c.fields.isEmpty then 4
    else if needsValidation app then 3 else if catalog.isEmpty then 1 else 2
  let model := model.setObjVal! "version" (toJson version)
  if catalog.isEmpty then return model
  return model.setObjVal! "enums" (enumCatalog catalog)

/-- Add the standalone POST, read and collection contracts to the same
model used for linked applications. Preserve the original standalone format. -/
def lower (app : SingleOperation s c e o) : Except String Json := do
  let model ← app.toTransitionModel.lower
  let model := model.setObjVal! "post" (.str app.post.path)
  let model := model.setObjVal! "responses" (responseTable o app.post.responses)
  let (model, _) ← (addRead model app.entity app.get).run {}
  let (model, _) ← (addCollection model app app.entity app.get app.collection).run {}
  return model

end Cohesive.Portable
