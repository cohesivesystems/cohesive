import Cohesive.Portable.Export

/-!
# Link a portable application

Resolve public and internal names before publication. Each transition goes through
the same verification path as a standalone operation. Store state declarations
once per root and keep protocol paths out of the transition definitions.
-/
namespace Cohesive.Portable
open Lean (Json toJson)

-- Versioned pairs belong to the wire format. Only lowering constructs them.
private structure Target where
  id : String
  revision : Nat
  deriving Lean.ToJson

-- A record update can change a definition while keeping its ID and revision.
-- Compare portable semantics before erasing the typed reference to a Target.
private inductive Definition where
  | command (model : Json)
  | query (owner projection : Json)
  | create (owner initial : Json)
  | workflow (fields : List String) (result : EnumSchema) (body : Json)
  deriving BEq

private structure Symbol where
  target : Target
  definition : Definition

private abbrev Symbols := Std.TreeMap String Symbol

private def register (symbols : Symbols) (sym : Symbol) : Except String Symbols := do
  let ref := sym.target
  if ref.id.isEmpty || ref.revision == 0 || ref.revision >= 2^53 then
    throw s!"invalid identity '{ref.id}@{ref.revision}'"
  if symbols.contains ref.id then throw s!"duplicate operation '{ref.id}'"
  return symbols.insert ref.id sym

private def resolve (symbols : Symbols) (sym : Symbol) : Except String Target := do
  let ref := sym.target
  let some declared := symbols[ref.id]? | throw s!"unresolved target '{ref.id}'"
  unless declared.target.revision == ref.revision do throw s!"stale target '{ref.id}@{ref.revision}'"
  unless declared.definition == sym.definition do
    throw s!"conflicting definition for '{ref.id}@{ref.revision}'"
  return declared.target

private def transitionModel {root : Entity s} (op : Operation root) (refs : List (Reference root))
    (inv : Expr s.shape .nil flag) (seeds : List (Record s.shape)) (repo : Repository) :
    TransitionModel s op.command (object op.event) (enumeration op.outcome) where
  entity := .declared root refs
  operation := op.id
  source := op.source
  action := op.action
  input := op.input
  invariant := inv
  seeds := seeds
  repository := repo

private def commandSymbol (op : Operation root) : Except String Symbol := do
  -- Compare only the operation. Its module supplies invariant, seeds and
  -- repository once, and verification runs once per registered transition.
  let model ← (transitionModel op [] (.lit true) [] .atomicEntity).lower
  return ⟨⟨op.id, op.revision⟩, .command (model.setObjVal! "source" .null)⟩

private def querySymbol (q : IR.PointRead root) : Except String Symbol := do
  return ⟨⟨q.id, q.revision⟩, .query (← lowerEntityContract root) (← q.lower)⟩

private def createTarget (c : IR.Create root) : Target := ⟨c.id, c.revision⟩

private def createSymbol {root : Entity s} (c : IR.Create root) : Except String Symbol := do
  return ⟨createTarget c, .create (← lowerEntityContract root) (encode s.shape c.initial)⟩

-- Rust and the generated client infer the request and result from the tree.
-- Collect both during lowering so unused declarations cannot silently disappear.
private structure ContractUse where
  keys : List String := []
  outcomes : List String := []

private abbrev FlowM := StateT ContractUse (Except String)

private def keyField (path : Path input text) : FlowM Json := do
  let some key := path.directName | throw "workflow keys must be direct text fields"
  unless Get.validPartition key do throw s!"invalid workflow key '{key}'"
  modify fun use => { use with keys := key :: use.keys }
  return .str key

private def flow (symbols : Symbols) : Workflow.Body input result → FlowM Json
  | .done outcome => do
    modify fun use => { use with outcomes := outcome.wire :: use.outcomes }
    return Json.mkObj [("done", .str outcome.wire)]
  | .existsRow q key yes no => do
    let target ← ofExcept (querySymbol q >>= resolve symbols)
    return Json.mkObj [("exists", Json.arr #[toJson target, ← keyField key, ← flow symbols yes, ← flow symbols no])]
  | .call op key cmd yes no => do
    let target ← ofExcept (commandSymbol op >>= resolve symbols)
    unless (op.input.violations cmd).isEmpty do throw s!"{op.id}: invalid workflow command"
    return Json.mkObj [("invoke", Json.arr #[toJson target, ← keyField key, encode op.command.shape cmd,
      ← flow symbols yes, ← flow symbols no])]

private def workflowSymbol (symbols : Symbols) : Workflow.Packed → Except String (Symbol × Json)
  | .pack (input := input) (result := result) w => do
    let (body, use) ← (flow symbols w.body).run {}
    unless input.names.mergeSort == use.keys.eraseDups.mergeSort do
      throw s!"{w.id}: workflow inputs must be distinct text keys used by the body"
    unless (result.cases.map Prod.snd).mergeSort == use.outcomes.eraseDups.mergeSort do
      throw s!"{w.id}: every workflow result case must occur in the body"
    return (⟨⟨w.id, w.revision⟩, .workflow input.names result body⟩, body)

private def handlerTarget (table : Symbols) (handler : Handler) : Except String Target := do
  let sym ← match handler with
    | .query q => querySymbol q
    | .mutation (.command op) => commandSymbol op
    | .mutation (.create c) => createSymbol c
    | .mutation (.workflow w) => Prod.fst <$> workflowSymbol table w
  resolve table sym

-- Reject ambiguous bindings before paying for solver calls. An ID segment
-- can overlap a literal only if that literal is a valid entity key.
private def overlaps (p q : String) : Bool :=
  let a := p.splitOn "/"
  let b := q.splitOn "/"
  a.length == b.length && (a.zip b).all fun (x, y) =>
    x == y || (x == "{id}" && Get.validPartition y) || (y == "{id}" && Get.validPartition x)

private def statuses : (h : Handler) → h.Responses → Except String Json
  | .mutation (.command op), table => do
    for (c, status) in table.entries do
      if status < 200 || status >= 600 || [204, 205, 304].contains status then
        throw s!"{op.id}: invalid HTTP status {status} for '{c.id}'"
    return table.lower
  | .query _, _ | .mutation (.create _), _ | .mutation (.workflow _), _ => pure (.arr #[])

private def bindings (table : Symbols) (entries : List Endpoint) : Except String (Array Json) := do
  let mut routes : List (String × String × Bool) := []
  let mut methods : List String := []
  let mut result := #[]
  for entry in entries do
    match entry with
    | .jsonLines method handler =>
      if method.isEmpty then throw "empty JSON Lines method"
      if methods.contains method then throw s!"duplicate JSON Lines method '{method}'"
      methods := method :: methods
      let target ← handlerTarget table handler
      result := result.push (Json.mkObj [("jsonLines", toJson (method, target))])
    | .http name path handler responses =>
      let (read, keyed) := match handler with
        | .query _ => (true, true)
        | .mutation (.command _) => (false, true)
        | .mutation _ => (false, false)
      if name.isEmpty || !(if keyed then Get.validPath path else
          path.startsWith "/" && ((path.splitOn "/").drop 1).all Get.validPartition) then
        throw s!"invalid HTTP binding '{name}' at '{path}'"
      if routes.any (fun (n, p, r) => n == name || (r == read && overlaps p path)) then
        throw s!"duplicate name or ambiguous route '{name}' at '{path}'"
      routes := (name, path, read) :: routes
      let target ← handlerTarget table handler
      let codes ← statuses handler responses
      result := result.push (Json.mkObj [("http", Json.arr #[.str name, .str path, toJson target, codes])])
  return result

private def symbols (app : Application) : Except String (Symbols × Array Json) := do
  if app.id.isEmpty || app.revision == 0 || app.revision >= 2^53 ||
      app.entities.isEmpty || app.endpoints.isEmpty then
    throw "expected a named, versioned application with entities and endpoints"
  let mut result := ({} : Symbols)
  let mut roots := ([] : List String)
  for group in app.entities do
    if roots.contains group.root.id then throw s!"duplicate entity '{group.root.id}'"
    roots := group.root.id :: roots
    for op in group.transitions do result ← register result (← commandSymbol op)
    for q in group.queries do result ← register result (← querySymbol q)
    for c in group.creates do result ← register result (← createSymbol c)
  let mut workflows := #[]
  for w in app.workflows do
    let (sym, body) ← workflowSymbol result w
    result ← register result sym
    workflows := workflows.push (toJson (sym.target, body))
  return (result, workflows)

private def moduleJson (app : Application) (group : EntityModule) : IO Json := do
  let mut transitions := #[]
  let mut state := Json.null
  for op in group.transitions do
    -- Verify every command, including those with no public binding.
    let model ← (transitionModel op group.references group.invariant group.seeds app.repository).verifiedModel
    let shared := ["entity", "domain", "seeds", "invariant", "repository"]
    state := Json.mkObj (shared.map fun k => (k, model.getObjValD k))
    let fields ← IO.ofExcept model.getObj?
    let body := shared.foldl (fun m k => m.erase k) fields
    transitions := transitions.push ((Json.obj body).setObjVal! "revision" (toJson op.revision))
  if transitions.isEmpty then throw (IO.userError s!"{group.root.id}: expected at least one transition")
  let queries ← IO.ofExcept (group.queries.mapM IR.PointRead.lower)
  let creates ← group.creates.mapM fun c => do
    unless group.root.partition.read c.initial == app.partition &&
        group.invariant.eval c.initial () && (({} : InputContract group.schema).violations c.initial).isEmpty do
      throw (IO.userError s!"{c.id}: unsafe or out-of-scope initializer")
    pure (toJson (createTarget c, encode group.schema.shape c.initial))
  return Json.mkObj [("state", state), ("transitions", .arr transitions),
    ("queries", toJson queries), ("creates", toJson creates)]

private def link (app : Application) : Except String (Array Json × Array Json) := do
  let (table, workflows) ← symbols app
  return (workflows, ← bindings table app.endpoints)

/-- Check membership, exact definitions, workflow contracts and route conflicts
in Lean without running a solver. Export additionally verifies each transition
and checks initializers. The host still admits the resulting artifact. -/
def Application.checkLinks (app : Application) : Except String Unit := do
  let _ ← link app
  return ()

/-- Verify every transition, including private workflow steps, then emit one
compact application artifact. Linking and solver failures emit no partial model.
The verification markers cover individual transitions, not workflow atomicity. -/
def Application.exportVerified (app : Application) : IO Unit := do
  let (workflows, endpoints) ← IO.ofExcept (link app)
  let modules ← app.entities.mapM (moduleJson app)
  IO.println (Json.mkObj [("application", toJson (⟨app.id, app.revision⟩ : Target)),
    ("partition", .str app.partition), ("entities", toJson modules),
    ("workflows", toJson workflows), ("endpoints", toJson endpoints)]).compress

end Cohesive.Portable
