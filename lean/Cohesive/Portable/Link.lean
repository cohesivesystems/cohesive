import Cohesive.Portable.Export

/-!
# Link a portable application

Resolve public and internal names before publication. Each transition goes through
the same verification path as a standalone operation. Store state declarations
once per root and keep protocol paths out of the transition definitions.
-/
namespace Cohesive.Portable
open Lean (Json toJson)

private inductive Kind where
  | transition | query | create | workflow
  deriving BEq

private abbrev Symbols := Std.TreeMap String (Nat × Kind)

private def register (symbols : Symbols) (ref : Target) (kind : Kind) : Except String Symbols := do
  if ref.id.isEmpty || ref.revision == 0 || ref.revision >= 2^53 then
    throw s!"invalid identity '{ref.id}@{ref.revision}'"
  if symbols.contains ref.id then throw s!"duplicate operation '{ref.id}'"
  return symbols.insert ref.id (ref.revision, kind)

private def resolve (symbols : Symbols) (ref : Target) : Except String Kind := do
  let some (rev, kind) := symbols[ref.id]? | throw s!"unresolved target '{ref.id}'"
  unless rev == ref.revision do throw s!"stale target '{ref.id}@{ref.revision}'"
  return kind

private def flow (symbols : Symbols) : Workflow → Except String Json
  | .done result => do
    if result.isEmpty then throw "empty workflow outcome"
    return Json.mkObj [("done", .str result)]
  | .existsRow q key yes no => do
    unless (← resolve symbols q) == .query && Get.validPartition key do throw s!"invalid query step '{q.id}'"
    return Json.mkObj [("exists", Json.arr #[toJson q, .str key, ← flow symbols yes, ← flow symbols no])]
  | .call action key input yes no => do
    let op := action.target
    unless (action.input.violations input).isEmpty do throw s!"{op.id}: invalid workflow command"
    let cmd := encode action.command.shape input
    unless (← resolve symbols op) == .transition && Get.validPartition key do throw s!"invalid command step '{op.id}'"
    return Json.mkObj [("invoke", Json.arr #[toJson op, .str key, cmd, ← flow symbols yes, ← flow symbols no])]

private def endpoint (symbols : Symbols) : Endpoint → Except String Json
  | .http name path ref => do
    let kind ← resolve symbols ref
    let keyed := kind == .transition || kind == .query
    if name.isEmpty || !(if keyed then Get.validPath path else
        path.startsWith "/" && ((path.splitOn "/").drop 1).all Get.validPartition) then
      throw s!"invalid HTTP binding '{name}' at '{path}'"
    return Json.mkObj [("http", Json.arr #[.str name, .str path, toJson ref])]
  | .jsonLines name ref => do
    let _ ← resolve symbols ref
    if name.isEmpty then throw "empty JSON Lines method"
    return Json.mkObj [("jsonLines", toJson (name, ref))]

-- Reject ambiguous bindings before paying for solver calls. An ID segment
-- can overlap a literal only if that literal is a valid entity key.
private def overlaps (p q : String) : Bool :=
  let a := p.splitOn "/"
  let b := q.splitOn "/"
  a.length == b.length && (a.zip b).all fun (x, y) =>
    x == y || (x == "{id}" && Get.validPartition y) || (y == "{id}" && Get.validPartition x)

private def bindings (table : Symbols) (entries : List Endpoint) : Except String (Array Json) := do
  let mut routes : List (String × String × Bool) := []
  let mut methods : List String := []
  let mut result := #[]
  for entry in entries do
    result := result.push (← endpoint table entry)
    match entry with
    | .jsonLines method _ =>
      if methods.contains method then throw s!"duplicate JSON Lines method '{method}'"
      methods := method :: methods
    | .http name path ref =>
      let read := (← resolve table ref) == .query
      if routes.any (fun (n, p, r) => n == name || (r == read && overlaps p path)) then
        throw s!"duplicate name or ambiguous route '{name}' at '{path}'"
      routes := (name, path, read) :: routes
  return result

private def symbols (app : Application) : Except String Symbols := do
  if app.id.isEmpty || app.revision == 0 || app.revision >= 2^53 ||
      app.entities.isEmpty || app.endpoints.isEmpty then
    throw "expected a named, versioned application with entities and endpoints"
  let mut result := ({} : Symbols)
  let mut roots := ([] : List String)
  for group in app.entities do
    if roots.contains group.root.id then throw s!"duplicate entity '{group.root.id}'"
    roots := group.root.id :: roots
    for op in group.transitions do result ← register result op.target .transition
    for q in group.queries do result ← register result q.target .query
    for c in group.creates do result ← register result c.target .create
  for (ref, _) in app.workflows do result ← register result ref .workflow
  return result

private def moduleJson (app : Application) (group : EntityModule) : IO Json := do
  let mut transitions := #[]
  let mut state := Json.null
  for op in group.transitions do
    -- Reuse the standalone proof obligations. A route is assigned only at linking.
    let model ← verifiedModel (s := group.schema) (c := op.command)
      (e := op.event) (o := op.outcome) {
        entity := .declared group.root group.references
        operation := op.id, source := op.source, action := op.action, input := op.input
        invariant := group.invariant, seeds := group.seeds, repository := app.repository
        post := ⟨"", op.responses⟩
      }
    let shared := ["entity", "domain", "seeds", "invariant", "repository"]
    state := Json.mkObj (shared.map fun k => (k, model.getObjValD k))
    let fields ← IO.ofExcept model.getObj?
    let body := (shared ++ ["post"]).foldl (fun m k => m.erase k) fields
    transitions := transitions.push ((Json.obj body).setObjVal! "revision" (toJson op.revision))
  if transitions.isEmpty then throw (IO.userError s!"{group.root.id}: expected at least one transition")
  let queries ← IO.ofExcept (group.queries.mapM IR.PointRead.lower)
  let creates ← group.creates.mapM fun c => do
    unless group.root.partition.read c.initial == app.partition &&
        group.invariant.eval c.initial () && (({} : InputContract group.schema).violations c.initial).isEmpty do
      throw (IO.userError s!"{c.id}: unsafe or out-of-scope initializer")
    pure (toJson (c.target, encode group.schema.shape c.initial))
  return Json.mkObj [("state", state), ("transitions", .arr transitions),
    ("queries", toJson queries), ("creates", toJson creates)]

/-- Verify every transition, including private workflow steps, then emit one
compact application artifact. Linking and solver failures emit no partial model.
The verification markers cover individual transitions, not workflow atomicity. -/
def Application.exportVerified (app : Application) : IO Unit := do
  let table ← IO.ofExcept (symbols app)
  let endpoints ← IO.ofExcept (bindings table app.endpoints)
  let workflows ← IO.ofExcept (app.workflows.mapM fun (ref, w) => do
    pure (toJson (ref, ← flow table w)))
  let modules ← app.entities.mapM (moduleJson app)
  IO.println (Json.mkObj [("application", toJson (⟨app.id, app.revision⟩ : Target)),
    ("partition", .str app.partition), ("entities", toJson modules),
    ("workflows", toJson workflows), ("endpoints", toJson endpoints)]).compress

end Cohesive.Portable
