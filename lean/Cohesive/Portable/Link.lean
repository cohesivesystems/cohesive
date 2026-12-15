import Cohesive.Portable.Export
import Cohesive.Portable.Query
import Cohesive.Portable.WorkflowJson

/-!
# Link a portable application

Resolve public and internal names before publication. Every command uses the same
verification path, including internal workflow steps. Store state declarations
once per root and keep protocol paths out of the transition definitions.
-/
namespace Cohesive.Portable
open Lean (Json toJson)

-- Derive a versioned dependency from each linked definition.
private abbrev Target := IR.Process.Ref

-- A record update can change a definition while keeping its ID and revision.
-- Compare portable semantics before erasing the typed reference to a Target.
private inductive Definition where
  | catalog (model : Json)
  | command (model : Json)
  | query (owner projection : Json)
  | create (owner initial : Json)
  | workflow (definition : IR.Process.Definition)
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

private def commandSymbol {s : Schema} {root : Binding s} (op : Command root cmd event result) :
    Except String Symbol := do
  -- Compare the command alone. The module owns the invariant, seeds and repository.
  let model : TransitionModel s cmd event result := {
    entity := root, operation := op.id, source := op.source, action := op.action, input := op.input,
    invariant := .lit true, seeds := [], repository := .atomicEntity }
  return ⟨⟨op.id, op.revision⟩, .command ((← model.lower).setObjVal! "source" .null)⟩

private def querySymbol (q : IR.PointRead root) : Except String Symbol := do
  return ⟨⟨q.id, q.revision⟩, .query (← lowerEntityContract root) (← q.lower)⟩

private def catalogSymbol (q : CatalogQuery db params result) : Except String Symbol := do
  let model ← q.plan.lowerQuery q.id q.revision q.source
  return ⟨⟨q.id, q.revision⟩, .catalog model⟩

private def createTarget (c : IR.Create root) : Target := ⟨c.id, c.revision⟩

private def createSymbol {root : Entity s} (c : IR.Create root) : Except String Symbol := do
  return ⟨createTarget c, .create (← lowerEntityContract root) (encode s.shape c.initial)⟩

-- Turn the structured body into an inspectable process. Branch order is
-- canonical. Scope and endpoint names never enter the task definitions.
private structure ContractUse where
  children : List Symbol := []
  keys : List String := []
  outcomes : List String := []
  targets : List String := []
  forks : List (String × List String × IR.Process.WorkLimits) := []
  joins : Nat := 0

private abbrev FlowM := StateT ContractUse (Except String)

/-- Resolve the lexical row separately from the invocation. Only direct
scalar columns can escape a row into a local task or predicate. -/
def workflowField (p : Path i k) : Option IR.Process.Field :=
  match p with
  | .down parent child => do
    guard (k matches .scalar _)
    guard (parent.directName == some "$row")
    return .row (← child.directName)
  | _ => .request <$> p.directName

private def inputField (path : Path input k) : FlowM IR.Process.Field := do
  let some field := workflowField path | throw "expected a direct request field or scalar result column"
  if let .request key := field then
    unless Get.validPartition key do throw s!"invalid workflow field '{key}'"
    modify fun use => { use with keys := key :: use.keys }
  return field

-- Preserve a constant row when all arguments are literals. Command rules
-- can then run directly on the typed values, before any writes take place.
private def arguments : {s : Shape} → Expr input .nil (object s) →
    FlowM (IR.Process.Arguments × Option (Record s))
  | .nil, .lit _ => pure ([], some ())
  | .field name k _, .cons v tail => do
    let (arg, value) ← (match v with
      | .left p => do pure (.input (← inputField p), none)
      | .lit x => pure (.lit k x, some x)
      | _ => throw s!"{name}: expected literal or input field" : FlowM (IR.Process.Argument × Option (Value k)))
    let (args, rest) ← arguments tail
    return ((name, arg) :: args, Prod.mk <$> value <*> rest)
  | _, _ => throw "expected named workflow arguments"

private def task (symbols : Symbols) : Workflow.Task input → FlowM IR.Process.Task
  | .someRows q args => do
    let target ← ofExcept (catalogSymbol q >>= resolve symbols)
    return .someRows target (← arguments args).1
  | .read q key policy => do
    let target ← ofExcept (querySymbol q >>= resolve symbols)
    if let some p := policy then ofExcept p.check
    return .evaluateRelation target (← inputField key) policy
  | .invoke op key cmd => do
    let target ← ofExcept (commandSymbol op >>= resolve symbols)
    let (args, constant) ← arguments cmd
    if let some row := constant then
      unless (op.input.violations row).isEmpty do throw s!"{op.id}: invalid workflow command"
    return .invokeTransition target (← inputField key) args

private def predicate : {k : Scalar} → Expr input .nil (.scalar k) → FlowM (IR.Process.Test k)
  | .enumeration _, .lit _ => throw "workflow enum predicate requires catalog support"
  | .integer, .lit n => do
    ofExcept (Wire.checkInteger n)
    return .lit n
  | .text, .lit v | .flag, .lit v => pure (.lit v)
  | _, .left p => do return .field (← inputField p)
  | _, .eq a b => do return .eq (← predicate a) (← predicate b)
  | _, .le a b => do return .le (← predicate a) (← predicate b)
  | _, .both a b => do return .both (← predicate a) (← predicate b)
  | _, .choose p a b => do return .choose (← predicate p) (← predicate a) (← predicate b)
  | _, .add .. | _, .sub .. => throw "workflow arithmetic requires overflow evidence"
  | _, .get .. | _, .right .. => throw "unsupported workflow expression"

-- Each child receives only the definitions that dominate that edge.
private inductive Context where
  | request | iteration | parallelRow | singleton | partitionChild
  deriving BEq

private structure Scope where
  bags : List (String × Target) := []
  context : Context := .request

private def checkResult (symbols : Symbols) (scope : Scope) (name : String)
    (q : CatalogQuery db params row) : FlowM Unit := do
  let target ← ofExcept (catalogSymbol q >>= resolve symbols)
  unless scope.context == .request && scope.bags.lookup name == some target do
    throw s!"unbound or incompatible query result '{name}'"

-- Both a child call's linking evidence and the declared process go through
-- this constructor. The call keeps only its exact reference after resolution.
private def definition (input : Schema) (result : EnumSchema) (entry : IR.Process.Flow result)
    (blocks : List (String × IR.Process.Flow result)) (recovery : IR.Process.Recovery)
    (finalizer : Option IR.Process.Child) : Except String IR.Process.Definition := do
  checkWorkflowInput input.shape
  let _ ← registerRefinements {} input
  unless input.fields.all (·.path.directName.isSome) do throw "nested paths are unsupported"
  return ⟨input, result, entry, blocks, recovery, finalizer⟩

private def flow (symbols : Symbols) (scope : Scope) :
    Workflow.Body input result → FlowM (IR.Process.Flow result)
  | .fetch name q args next => do
    if scope.context != .request || !Get.validPartition name || (scope.bags.map Prod.fst).contains name then
      throw s!"invalid query binding '{name}'"
    let target ← ofExcept (catalogSymbol q >>= resolve symbols)
    let (values, _) ← arguments args
    let tail ← flow symbols {scope with bags := (name, target) :: scope.bags} next
    return .fetch name target values tail
  | .nonempty name q empty next => do
    checkResult symbols scope name q
    modify fun s => {s with outcomes := empty.id :: s.outcomes}
    return .nonempty name empty (← flow symbols scope next)
  | .one name q empty multiple next => do
    checkResult symbols scope name q
    modify fun s => {s with outcomes := empty.id :: multiple.id :: s.outcomes}
    let tail ← flow symbols {context := .singleton} next
    return .one name empty multiple tail
  | .forEach name q policy action next => do
    checkResult symbols scope name q
    let policy ← ofExcept policy.lower
    let context := match policy, action with
      | .partitioned .., .invokeProcess .. => Context.partitionChild
      | .sequential, _ => .iteration
      | _, _ => .parallelRow
    let body ← flow symbols {context} action
    return .forEach name policy body (← flow symbols scope next)
  | .invokeProcess (params := params) (out := out) ref entry labels block args accepted rejected next => do
    unless scope.context == .partitionChild && (next matches .advance) do
      throw "require child must be the only statement in a partitioned parallel for"
    -- Compare the full referenced definition after all workflow declarations
    -- have been collected. Its private fields never enter the parent's scope.
    let (child, uses) ← ofExcept ((flow symbols {} entry).run {})
    unless uses.children.isEmpty do throw "nested child workflows are unsupported"
    let continuations ← (List.finRange labels.length).mapM fun i => do
      let (body, usage) ← ofExcept ((flow symbols {} (block i)).run {})
      unless usage.children.isEmpty do throw "nested child workflows are unsupported"
      pure (labels[i], body)
    let blocks := continuations.mergeSort (fun a b => a.1 ≤ b.1)
    let model ← ofExcept (definition params out child blocks .continueAttempt none)
    let expected : Symbol := ⟨ref, .workflow model⟩
    modify fun s => {s with children := expected :: s.children, outcomes := rejected.id :: s.outcomes}
    return .invokeProcess ref (← arguments args).1 ⟨out, accepted⟩ rejected
  | .advance => do
    unless scope.context == .iteration || scope.context == .parallelRow do throw "advance outside iteration"
    return .advance
  | .done outcome => do
    modify fun use => { use with outcomes := outcome.id :: use.outcomes }
    return .done outcome
  | .fail outcome => do
    modify fun use => { use with outcomes := outcome.id :: use.outcomes }
    return .fail outcome
  | .perform action yes no => do
    return .perform (← task symbols action) (← flow symbols scope yes) (← flow symbols scope no)
  | .choice test yes no => do
    return .choice (← predicate test) (← flow symbols scope yes) (← flow symbols scope no)
  | .matchText key pattern yes no => do
    return .matchText (← inputField key) pattern (← flow symbols scope yes) (← flow symbols scope no)
  | .parallel branches limits policy yes no => do
    if scope.context == .parallelRow then throw "nested parallel work is unsupported"
    ofExcept (policy.check (branches.map (·.id)) limits)
    if let some edge := policy.onCancellation then
      modify fun s => {s with targets := edge.target :: s.targets}
    let mut linked : Array IR.Process.Branch := #[]
    for branch in branches.mergeSort (fun a b => a.id ≤ b.id) do
      if !Get.validPartition branch.id || branch.tasks.isEmpty ||
          branch.capacity.any (fun c => !(limits.capacityDomains.map Prod.fst).contains c) then
        throw s!"invalid fork branch '{branch.id}'"
      linked := linked.push ⟨branch.id, branch.capacity, ← branch.tasks.mapM (task symbols)⟩
    return .fork linked.toList limits policy (← flow symbols scope yes) (← flow symbols scope no)
  | .effect spec => do
    if scope.context != .request then throw "row actions cannot suspend"
    let edges ← ofExcept spec.edges
    for path in spec.inputs do
      if path.binding.trimAscii.isEmpty || path.fields.any (·.trimAscii.isEmpty) then
        throw "invalid process value path"
      if path.binding == "input" then
        match path.fields with
        | [] => modify fun s => {s with keys := input.names ++ s.keys}
        | [field] => modify fun s => {s with keys := field :: s.keys}
        | _ => throw "nested process input is unsupported"
    modify fun s => {s with targets := edges.map (·.target) ++ s.targets}
    match spec with
    | .fork branches limits label =>
      modify fun s => {s with forks := (label, branches.map (·.id), limits) :: s.forks}
    | .join .. => modify fun s => {s with joins := s.joins + 1}
    | _ => pure ()
    return .effect spec.canonical

private def workflowSymbol (doc : IR.Process.Document) : Symbol :=
  ⟨doc.target, .workflow doc.definition⟩

private def lowerWorkflow (symbols : Symbols) :
    Workflow.Packed → Except String (IR.Process.Document × List Symbol)
  | .pack (input := input) (result := result) w => do
    let labels := w.continuations.map Prod.fst
    unless labels.all Get.validPartition && labels.eraseDups.length == labels.length do
      throw s!"{w.id}: invalid or duplicate continuation"
    let (entry, initial) ← (flow symbols {} w.body).run {}
    let mut use := initial
    let mut graph : Std.TreeMap String (List String) := {}
    let mut joins : Std.TreeMap String IR.Process.JoinPolicy := {}
    let mut blocks : Array (String × IR.Process.Flow result) := #[]
    for (label, b) in w.continuations.mergeSort (fun a b => a.1 ≤ b.1) do
      let (block, state) ← (flow symbols {} b).run {use with targets := []}
      graph := graph.insert label state.targets
      if let .effect (.join policy _) := block then joins := joins.insert label policy
      use := {state with targets := state.targets ++ use.targets}
      blocks := blocks.push (label, block)
    for label in use.targets do
      unless labels.contains label do throw s!"{w.id}: unknown continuation '{label}'"
    -- Walk from the entry. An isolated cycle cannot justify its own declarations.
    let mut pending := initial.targets
    let mut reached : Std.TreeSet String := {}
    for _ in [:labels.length] do
      if pending.isEmpty then break
      let mut next := []
      for label in pending do
        unless reached.contains label do
          reached := reached.insert label
          next := graph.getD label [] ++ next
      pending := next
    for label in labels do
      unless reached.contains label do throw s!"{w.id}: unreachable continuation '{label}'"
    -- A scheduled join has a single owner and a distinct resumption label.
    if use.joins != joins.size then throw s!"{w.id}: join requires its own continuation"
    for (label, ids, limits) in use.forks do
      let some p := joins[label]? | throw s!"{w.id}: missing or shared join '{label}'"
      p.check ids limits
      joins := joins.erase label
    unless joins.isEmpty do throw s!"{w.id}: join without fork"
    if let some f := w.finalizer then
      let _ ← (IR.Process.Effect.cancellationFinalizer f).edges
    unless input.shape.names.eraseDups == input.shape.names && input.shape.names.all Get.validPartition &&
        (input.shape.names.mergeSort == use.keys.eraseDups.mergeSort) do
      throw s!"{w.id}: invalid workflow inputs"
    unless (result.cases.map Prod.fst).mergeSort == use.outcomes.eraseDups.mergeSort do
      throw s!"{w.id}: every workflow result case must occur in the body"
    let body ← definition input result entry blocks.toList w.recovery w.finalizer
    return (⟨⟨w.id, w.revision⟩, w.source, body⟩, use.children)

/-- Verify an exact typed dependency independently of declaration order. -/
private def checkChildren (symbols : Symbols) (children : List Symbol) : Except String Unit := do
  for child in children do discard (resolve symbols child)

/-- Lower against an empty local catalog. A scheduler can inspect the linked
graph without accepting entity calls or arbitrary host-language continuations. -/
def Workflow.lowerStandalone (w : Workflow input result) : Except String IR.Process.Document := do
  let (doc, children) ← lowerWorkflow {} (.pack w)
  checkChildren {} children
  let _ ← register {} (workflowSymbol doc)
  return doc

/-- Check a standalone process without selecting a scheduler. -/
def Workflow.checkStandalone (w : Workflow input result) : Except String Unit :=
  discard w.lowerStandalone

private def handlerTarget (table : Symbols) (handler : Handler) : Except String Target := do
  let sym ← match handler with
    | .catalog q => catalogSymbol q
    | .query q => querySymbol q
    | .mutation (.command op) => commandSymbol op
    | .mutation (.create c) => createSymbol c
    | .mutation (.workflow w) => do
      let (doc, children) ← lowerWorkflow table w
      checkChildren table children
      pure (workflowSymbol doc)
  resolve table sym

-- Reject ambiguous bindings before paying for solver calls. An ID segment
-- can overlap a literal only if that literal is a valid entity key.
private def overlaps (p q : String) : Bool :=
  let a := p.splitOn "/"
  let b := q.splitOn "/"
  let key := fun x => x == "{id}" || x == "{partition}"
  a.length == b.length && (a.zip b).all fun (x, y) =>
    x == y || (key x && (key y || Get.validPartition y)) || (key y && Get.validPartition x)

private def decisionPath (root : Binding s) (path : String) : Bool :=
  match root with
  | .external _ => Get.validPath path
  | .declared .. =>
    let parts := path.splitOn "/"
    parts.count "{partition}" == 1 && parts.idxOf "{partition}" < parts.idxOf "{id}" &&
      Get.validPath (path.replace "{partition}" "partition")

private def checkRoute (routes : List (String × String × Bool)) (name path : String)
    (read valid : Bool) : Except String Unit := do
  if name.isEmpty || !valid then throw s!"invalid HTTP binding '{name}' at '{path}'"
  if routes.any (fun (n, p, r) => n == name || (r == read && overlaps p path)) then
    throw s!"duplicate name or ambiguous route '{name}' at '{path}'"

private def checkStatuses (id : String) (pairs : List (String × Nat)) : Except String Json := do
  for (name, status) in pairs do
    if status < 200 || status >= 600 || [204, 205, 304].contains status then
      throw s!"{id}: invalid HTTP status {status} for '{name}'"
  return toJson pairs

private def closedStatuses (id : String) (table : ClosedResponses schema) : Except String Json :=
  checkStatuses id (table.entries.map fun (c, n) => (c.id, n))

private def decisionStatuses (sym : Symbol) : (o : Contract) → Responses o → Except String Json
  | .scalar .text, table => do
    let .command model := sym.definition | throw "expected command"
    unless model.getObjValD "textOutcomes" == toJson (table.map Prod.fst) do
      throw s!"{sym.target.id}: expected one status per distinct guard and return outcome in order"
    checkStatuses sym.target.id table
  | .scalar (.enumeration _), table => closedStatuses sym.target.id table
  | .scalar .integer, impossible | .scalar .flag, impossible
  | .object _, impossible | .optional _, impossible | .collection _, impossible => nomatch impossible

private def statuses : (h : Handler) → h.Responses → Except String Json
  | .mutation (.command op), table => closedStatuses op.id table
  | .catalog _, _ | .query _, _ | .mutation (.create _), _ | .mutation (.workflow _), _ => pure (.arr #[])

private def bindings (table : Symbols) (entries : List Endpoint) : Except String (Array Json) := do
  let mut routes : List (String × String × Bool) := []
  let mut methods : List String := []
  let mut result := #[]
  for entry in entries do
    match entry with
    | .decision (root := root) (outcome := outcome) name path op responses =>
      checkRoute routes name path false (decisionPath root path)
      routes := (name, path, false) :: routes
      let sym ← commandSymbol op
      let target ← resolve table sym
      result := result.push (Json.mkObj [("decision", .arr #[.str name, .str path,
        toJson target, ← decisionStatuses sym outcome responses, .null])])
    | .projected name path op responses query =>
      checkRoute routes name path false (Get.validPath path)
      routes := (name, path, false) :: routes
      let target ← resolve table (← commandSymbol op)
      let projection ← resolve table (← querySymbol query)
      result := result.push (Json.mkObj [("decision", .arr #[.str name, .str path,
        toJson target, ← closedStatuses op.id responses, toJson projection])])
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
        | .catalog _ | .mutation _ => (false, false)
      checkRoute routes name path read (if keyed then Get.validPath path else
        path.startsWith "/" && ((path.splitOn "/").drop 1).all Get.validPartition)
      routes := (name, path, read) :: routes
      let target ← handlerTarget table handler
      let codes ← statuses handler responses
      result := result.push (Json.mkObj [("http", Json.arr #[.str name, .str path, toJson target, codes])])
  return result

private def readSymbol : (b : Binding s) → b.Query → Except String Symbol
  | .declared .., q => querySymbol q
  | .external _, q => nomatch q

private def initializerSymbol : (b : Binding s) → b.Create → Except String Symbol
  | .declared .., c => createSymbol c
  | .external _, c => nomatch c

private def symbols (app : Application) : Except String (Symbols × Array IR.Process.Document) := do
  if app.id.isEmpty || app.revision == 0 || app.revision >= 2^53 ||
      (app.entities.isEmpty && app.queries.isEmpty) || app.endpoints.isEmpty then
    throw "expected a named, versioned application with entities or queries and endpoints"
  let mut result := ({} : Symbols)
  let mut roots := ([] : List String)
  let mut refinements := ({} : Std.TreeMap String Refinement)
  for group in app.entities do
    if roots.contains group.root.id then throw s!"duplicate entity '{group.root.id}'"
    roots := group.root.id :: roots
    refinements ← registerRefinements refinements group.schema
    for .pack (cmd := cmd) op in group.transitions do
      refinements ← registerRefinements refinements cmd
      result ← register result (← commandSymbol op)
    for q in group.queries do result ← register result (← readSymbol group.root q)
    for c in group.creates do result ← register result (← initializerSymbol group.root c)
  for .pack q in app.queries do result ← register result (← catalogSymbol q)
  let mut workflows := #[]
  let mut dependencies := []
  for w in app.workflows do
    let .pack (input := input) _ := w
    refinements ← registerRefinements refinements input
    let (doc, children) ← lowerWorkflow result w
    dependencies := children ++ dependencies
    result ← register result (workflowSymbol doc)
    workflows := workflows.push doc
  checkChildren result dependencies
  return (result, workflows)

private def lowerRead : (b : Binding s) → b.Query → Except String Json
  | .declared .., q => q.lower
  | .external _, q => nomatch q

private def lowerCreate (partition : String) (inv : Expr s.shape .nil flag) :
    (b : Binding s) → b.Create → IO Json
  | .external _, c => nomatch c
  | .declared root _, c => do
    unless root.partition.read c.initial == partition &&
        inv.eval c.initial () && (({} : InputContract s).violations c.initial).isEmpty do
      throw (IO.userError s!"{c.id}: unsafe or out-of-scope initializer")
    pure (toJson (createTarget c, encode s.shape c.initial))

private def moduleJson (app : Application) (group : EntityModule) : IO Json := do
  let mut transitions := #[]
  let mut state := Json.null
  for .pack op in group.transitions do
    -- Verify every command, including those with no public binding.
    let model ← (group.model op app.repository).verifiedModel
    let layout := if (model.getObjVal? "domain").isOk then "domain" else "state"
    let shared := ["entity", layout, "seeds", "invariant", "repository"]
    state := Json.mkObj (shared.map fun k => (k, model.getObjValD k))
    let fields ← IO.ofExcept model.getObj?
    let body := shared.foldl (fun m k => m.erase k) fields
    transitions := transitions.push ((Json.obj body).setObjVal! "revision" (toJson op.revision))
  if transitions.isEmpty then throw (IO.userError s!"{group.root.id}: expected at least one transition")
  let queries ← IO.ofExcept (group.queries.mapM (lowerRead group.root))
  let creates ← group.creates.mapM (lowerCreate app.partition group.invariant group.root)
  return Json.mkObj [("state", state), ("transitions", .arr transitions),
    ("queries", toJson queries), ("creates", toJson creates)]

private def link (app : Application) : Except String (Array IR.Process.Document × Array Json) := do
  let (table, workflows) ← symbols app
  return (workflows, ← bindings table app.endpoints)

/-- Check membership, exact definitions, workflow contracts and route conflicts
in Lean without running a solver. Export additionally verifies each transition
and checks initializers. The host still admits the resulting artifact. -/
def Application.checkLinks (app : Application) : Except String Unit := do
  let _ ← link app
  return ()

/-- Inspect linked process definitions in application order, before encoding.
This performs the same local contract, link and route checks as export. -/
def Application.processDefinitions (app : Application) : Except String (Array IR.Process.Document) := do
  return (← link app).1

/-- Inspect derived process bodies as JSON, including scheduler-only instructions.
This checks local symbols and control transfers without invoking a solver or host.
External contracts and the availability of recorded bindings require a scheduler. -/
def Application.processModels (app : Application) : Except String Json := do
  let workflows ← app.processDefinitions
  return .arr (← workflows.mapM IR.Process.Document.toJsonPair)

/-- Verify every transition, including private workflow steps, then emit one
compact application artifact. Linking and solver failures emit no partial model.
The verification markers cover individual transitions, not workflow atomicity. -/
def Application.exportVerified (app : Application) : IO Unit := do
  let (workflows, endpoints) ← IO.ofExcept (link app)
  let models ← IO.ofExcept (workflows.mapM IR.Process.Document.toJsonPair)
  let modules ← app.entities.mapM (moduleJson app)
  let queries ← app.queries.mapM fun (.pack q) => IO.ofExcept (q.plan.lowerQuery q.id q.revision q.source)
  IO.println (Json.mkObj [("queries", toJson queries), ("application", toJson (⟨app.id, app.revision⟩ : Target)),
    ("partition", .str app.partition), ("entities", toJson modules),
    ("workflows", .arr models), ("endpoints", toJson endpoints)]).compress

end Cohesive.Portable
