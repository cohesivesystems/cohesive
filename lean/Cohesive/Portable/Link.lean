import Cohesive.Portable.EventScope
import Cohesive.Portable.ApplicationIR
import Cohesive.Portable.Lower
import Cohesive.Portable.QueryLower

/-!
# Link a portable application

Resolve public and internal names before publication. Every command uses the same
verification path, including internal workflow steps. Store state declarations
once per root and keep protocol paths out of the transition definitions.
-/
namespace Cohesive.Portable

-- Derive a versioned dependency from each linked definition.
private abbrev Target := IR.Ref

-- A record update can change a definition while keeping its ID and revision.
-- Compare portable semantics before erasing the typed reference to a Target.
private inductive Definition where
  | catalog (model : IR.Query.Definition)
  | command (model : IR.Transition.Definition) (initial : Option IR.Initializer)
  | query (model : IR.ReadDefinition)
  | create (model : IR.Initializer)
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

-- Keep the full template through symbol comparison. A caller can otherwise
-- substitute a different seed behind an unchanged ID and revision.
private def initialDefinition : (root : Binding s) → root.Create → Except String IR.Initializer
  | .external _, c => nomatch c
  | .declared .., c => do return (← c.definition.run {}).1

private def commandSymbol {s : Schema} {root : Binding s} (op : Command root cmd event result) :
    Except String Symbol := do
  let doc ← op.lower
  let initial ← op.createIfAbsent.mapM (initialDefinition root)
  return ⟨doc.target, .command doc.definition initial⟩

/-- Resolve a typed dependency against the owning module, including the
initializer and decision semantics. No public endpoint is required. -/
def EntityModule.resolveCommand {s : Schema} {root : Binding s} (m : EntityModule) (op : Command root cmd event result) :
    Except String IR.Ref := do
  let mut symbols : Symbols := {}
  for .pack declared in m.transitions do
    symbols ← register symbols (← commandSymbol declared)
  resolve symbols (← commandSymbol op)

private def querySymbol (q : IR.PointRead root) : Except String Symbol := do
  let (d, _) ← q.definition.run {}
  return ⟨d.target, .query d⟩

private def queryDocumentSymbol (doc : IR.Query.Document) : Symbol :=
  ⟨doc.target, .catalog doc.definition⟩

private def catalogSymbol (q : CatalogQuery db params result) : Except String Symbol :=
  queryDocumentSymbol <$> q.lower

private def createSymbol {root : Entity s} (c : IR.Create root) : Except String Symbol := do
  let (d, _) ← c.definition.run {}
  return ⟨d.target, .create d⟩

-- Turn the structured body into an inspectable process. Branch order is
-- canonical. Scope and endpoint names never enter the task definitions.
private structure ContractUse where
  owner : String
  declaration : String := ""
  children : List Symbol := []
  keys : List String := []
  outcomes : List String := []
  completions : List (Option (IR.Ref × Wire.Layout)) := []
  targets : List String := []
  forks : List (String × List IR.Process.ScheduledBranch × IR.Process.WorkLimits) := []
  joins : Nat := 0
  undated : Nat := 0
  tickets : List String := []
  sends : List String := []
  awaitsTurn : Bool := false
  replies : Bool := false
  receives : Bool := false
  cancellationRoots : List String := []
  parallelWork : Bool := false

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

-- Keep public response fields disjoint from the synthetic collection count.
private def checkReply : Nat → Wire.Layout → Except String Unit
  | 0, _ => throw "reply nesting limit exceeded"
  | fuel + 1, fields => do
    let names := fields.map Prod.fst
    unless !names.isEmpty && names.all Get.validPartition && names.eraseDups.length == names.length do
      throw "invalid reply record fields"
    for (_, kind) in fields do
      match kind with
      | .object child | .collection child => checkReply fuel child
      | .integer | .text | .flag => pure ()
      | _ => throw "unsupported request reply field"

private def checkTerm (field : F → FlowM Unit) : {k : Scalar} → IR.Expression F k → FlowM Unit
  | .integer, .lit n => ofExcept (IR.checkInteger n)
  | .enumeration _, _ => throw "workflow enum expressions require catalog support"
  | _, .lit _ => pure ()
  | _, .field p => field p
  | _, .eq a b | _, .le a b | _, .both a b | _, .add a b | _, .sub a b => do
    checkTerm field a
    checkTerm field b
  | _, .scaleBy a factor => do
    ofExcept (IR.checkScaleFactor factor)
    checkTerm field a
  | _, .choose test a b => do
    checkTerm field test
    checkTerm field a
    checkTerm field b

-- Element selectors have only the current row in scope. The host checks
-- every field against the pinned layout, even for an empty collection.
private def checkExpression (e : IR.Expression IR.Process.BoundField k) : FlowM Unit :=
  checkTerm (fun p => do
    if p.binding == "input" then
      let [key] := p.fields | throw "expected direct workflow input"
      modify fun s => {s with keys := key :: s.keys}
    else unless Get.validPartition p.binding do throw "invalid result binding"
    let checkPath := fun (path : List String) => do
      unless !path.isEmpty && path.all Get.validPartition do throw "invalid row selector"
    if let some (op, predicate) := p.rows then
      if let some test := predicate then checkTerm checkPath test.term
      match op with
      | .count => pure ()
      | .elementAt n path =>
        if n >= IR.Process.replyRows then throw "index exceeds reply row bound"
        checkPath path
      | .sum t | .minimum t | .maximum t => checkTerm checkPath t.term
      | .any t | .all t => checkTerm checkPath t.term) e

-- Match arguments by name, then emit them in the callee's declaration order.
private def boundArguments (args : IR.Process.Arguments) : Shape → FlowM IR.Process.Arguments
  | .nil => pure []
  | .field name (.scalar expected) tail => do
    let some arg := args.lookup name | throw s!"missing bound argument '{name}'"
    match arg with
    | .computed (k := actual) e =>
      unless expected == actual do throw s!"incompatible argument '{name}'"
      checkExpression e
    | .bound path =>
      unless Get.validPartition path.binding && path.binding != "input" do
        throw "expected a continuation binding"
    | _ => throw "expected a bound expression"
    return (name, arg) :: (← boundArguments args tail)
  | .field name _ _ => throw s!"expected a scalar command argument '{name}'"

private def task (symbols : Symbols) : Workflow.Task input → FlowM IR.Process.Task
  | .forward (cmd := cmd) op key args => do
    let target ← ofExcept (commandSymbol op >>= resolve symbols)
    unless args.length == cmd.shape.names.length do throw "invalid bound command fields"
    return .invokeTransition target (← inputField key) (← boundArguments args cmd.shape)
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

-- Wrap only the local check. A child failure must never acquire the
-- location of every ancestor on the way back to the declaration.
private def atStatement (sites : Workflow.SourceMap) (check : FlowM α) : FlowM α := fun use =>
  (check.run use).mapError fun reason =>
    let source := (sites.span?.map toString).getD use.declaration
    if source.isEmpty then reason else s!"{source} ({use.owner}): {reason}"

private def predicate (test : Expr input .nil flag) : FlowM (IR.Process.Test .flag) := do
  if (Arithmetic.expression test).isSome then
    throw "workflow arithmetic requires overflow evidence in a guard. Compare fields directly, compute a checked value in the fetched relation, or move the calculation into a verified transition."
  IR.Expression.lower (fun p => inputField p) (fun _ => throw "unsupported workflow expression")
    (fun _ => throw "workflow enum predicate requires catalog support") test

-- Each child receives only the definitions that dominate that edge.
private inductive Context where
  | request | iteration | parallelRow | singleton | partitionChild | transaction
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
    (blocks : List (String × IR.Process.Flow result)) (durability : IR.Process.WorkflowDurability)
    (recovery : IR.Process.Recovery)
    (finalizer : Option IR.Process.Child) (isolation : Option IR.Isolation := none) :
    Except String IR.Process.Definition := do
  if isolation.isSome || entry.hasScopes || blocks.any (·.2.hasScopes) then
    let supported := (durability == .optional && recovery == .ephemeral) ||
      (isolation.isNone && durability == .required && recovery != .restartAttempt)
    unless supported && blocks.isEmpty && finalizer.isNone do
      throw "atomic workflow requires finite serial execution and a compatible recovery policy"
  checkWorkflowInput input.shape
  -- An accepted invocation must have a restart policy. A separately authored
  -- restartAttempt remains visible for targets that can honor it.
  let policy := if durability == .required && recovery == .ephemeral then .continueAttempt else recovery
  return ⟨← input.lower, result, entry, blocks, isolation, durability, policy, finalizer, none⟩

-- Derive the output contract from the linked producer. A script cannot
-- assign a different schema to the selected field.
private def projectionSchema (field : String) : Workflow.Task input → Except String IR.Ref
  | .read q .. => column q.result
  | .invoke .. =>
    match field with
    | "applied" => pure ⟨"scalar/flag", 1⟩
    | "outcome" => pure ⟨"scalar/text", 1⟩
    | _ => throw "unknown command result field"
  | _ => throw "expected point read or transition"
where
  column : Shape → Except String IR.Ref
    | .nil => throw "unknown point result field"
    | .field name kind tail =>
      if name != field then column tail else
        match kind with
        | .scalar .flag => pure ⟨"scalar/flag", 1⟩
        | .scalar .integer => pure ⟨"scalar/integer", 1⟩
        | .scalar .text => pure ⟨"scalar/text", 1⟩
        | _ => throw "unsupported task result type"

private def checkResultProjection (layout : Wire.Layout) (args : List (String × IR.Process.PolicyValue)) : FlowM Unit := do
  for ((_, kind), (_, field)) in layout.zip args do
    let some (.expr (k := k) term) := field.computed? | do
      unless field.binding != "input" && !field.fields.isEmpty &&
          (kind matches .object _ | .collection _) do throw "expected a structured binding"
      continue
    unless field.binding == "input" && field.fields.isEmpty do throw "ambiguous result expression"
    checkExpression term
    unless (match k, kind with
      | .integer, .integer | .flag, .flag | .text, .text => true
      | _, _ => false) do throw "child result type mismatch"

private def linkEffect (input : Shape) (scope : Scope) (spec : IR.Process.Effect) :
    FlowM (IR.Process.Flow result) := do
  if scope.context != .request then throw "row actions cannot suspend"
  if let .reply .. := spec then modify fun s => {s with replies := true}
  if spec.requiresScope then modify fun s => {s with undated := s.undated + 1}
  if let .awaitMatch clauses _ := spec then
    for clause in clauses do
      let checkOperand (p : IR.Process.PolicyValue) (expected : Scalar) : FlowM Unit := do
        if let some (.expr (k := k) e) := p.computed? then
          unless p.binding == "input" && p.fields.isEmpty && k == expected do
            throw "invalid await expression or result type"
          checkExpression e
      match clause.source with
      | .timer due => checkOperand due .integer
      | .signal _ _ (some g) | .inbound _ _ (some g) .. => checkOperand g .flag
      | _ => pure ()
      if let .inbound _ fields _ ticket responses := clause.source then
        if (← get).tickets.contains ticket then throw "duplicate obligation producer"
        modify fun s => {s with tickets := ticket :: s.tickets}
        ofExcept (checkReply IR.Process.replyDepth fields)
        for response in responses do ofExcept (checkReply IR.Process.replyDepth response.payload)
      if (clause.source matches .signal .. | .interaction _ _ none _) then
        modify fun s => {s with receives := true}
      if let .signal _ fields _ := clause.source then
        ofExcept (checkReply IR.Process.replyDepth fields)
  if let .completeRecord response source args := spec then
    let outcome ← ofExcept (EnumSchema.decode result response.outcome)
    ofExcept (checkReply IR.Process.replyDepth response.payload)
    if source.isNone then
      checkResultProjection response.payload args
    modify fun s => {s with
      outcomes := outcome.id :: s.outcomes,
      completions := some (response.contract, response.payload) :: s.completions}
  if let .forkOwned _ _ jobs .. := spec then
    for ⟨_, args⟩ in jobs do
      for (_, .expr term) in args do checkExpression term
  if let .invokeOwned _ _ _ _ args .. := spec then
    for (_, .expr term) in args do checkExpression term
  if let .exchange _ _ fields args _ _ branches := spec then
    let roots := branches.filterMap (fun b => b.onCancellation.map (·.target))
    modify fun s => {s with cancellationRoots := roots ++ s.cancellationRoots}
    ofExcept (checkReply IR.Process.replyDepth fields)
    for (_, .expr term) in args do checkExpression term
    for branch in branches do
      if let some layout := branch.reply? then ofExcept (checkReply IR.Process.replyDepth layout)
  if let .request _ _ _ _ branches := spec then
    for branch in branches do
      if let some fields := branch.reply? then
        ofExcept (checkReply IR.Process.replyDepth fields)
  if let .repeatAcrossActivation policy .. := spec then
    let operands := [policy.continueWhen, policy.progress] ++
      policy.state.toList.flatMap (fun state => [state.initial, state.next])
    for v in operands do
      if let some (.expr e) := v.computed? then
        unless v.binding == "input" && v.fields.isEmpty do throw "ambiguous recurrence operand"
        checkExpression e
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
    modify fun s => {s with forks := (label, branches, limits) :: s.forks}
  | .join .. => modify fun s => {s with joins := s.joins + 1}
  | _ => pure ()
  return .effect spec.canonical

private def checkArguments (params : Schema) (args : List (String × IR.Process.Computation)) : FlowM Unit := do
  let fields ← ofExcept (Wire.nestedFields params.shape |>.run {} |>.map Prod.fst)
  unless fields.map Prod.fst == args.map Prod.fst do throw "child input fields mismatch"
  for ((_, kind), (_, .expr (k := k) _)) in fields.zip args do
    unless (match k, kind with
      | .integer, .integer | .flag, .flag | .text, .text => true
      | _, _ => false) do throw "child argument type mismatch"

-- Use the same definition and terminal-contract check for invocations,
-- homogeneous forks and each individual member of a projected fork.
private def linkOwned (params : Schema) (out : EnumSchema) (target : IR.Ref)
    (durability : IR.Process.WorkflowDurability) (expectedResult : Option (IR.Ref × Wire.Layout))
    (entry : FlowM (IR.Process.Flow out)) (labels : List String)
    (block : Fin labels.length → FlowM (IR.Process.Flow out)) : FlowM Unit := do
    let (child, uses) ← ofExcept (entry.run {owner := target.id})
    unless uses.children.isEmpty do throw "nested owned child"
    let mut completions := uses.completions
    let mut blocks := #[]
    for i in List.finRange labels.length do
      let (body, usage) ← ofExcept ((block i).run {owner := target.id})
      unless usage.children.isEmpty do throw "nested owned child"
      completions := usage.completions ++ completions
      blocks := blocks.push (labels[i], body)
    unless completions.all (· == expectedResult) && (expectedResult.isNone || !completions.isEmpty) do
      throw "child completion disagrees with invocation result"
    let model ← ofExcept (definition params out child blocks.toList durability .ephemeral none)
    let expected : Symbol := ⟨target, .workflow model⟩
    modify fun s => {s with children := expected :: s.children}

private def flow (symbols : Symbols) (scope : Scope) (sites : Workflow.SourceMap) :
    Workflow.Body input result → FlowM (IR.Process.Flow result)
  | .saga level body undoLevel undo next => do
    unless scope.context == .request do throw "saga inside a transaction or row"
    let tx : Scope := {context := .transaction}
    return .saga level (← flow symbols tx (sites.child 0) body) undoLevel (← flow symbols tx (sites.child 1) undo)
      (← flow symbols scope (sites.child 2) next)
  | .atomic level body next => do
    unless scope.context == .request do throw "nested or row transactions are unsupported"
    return .atomic level (← flow symbols {context := .transaction} (sites.child 0) body)
      (← flow symbols scope (sites.child 1) next)
  | .rollback reason handler => do
    unless scope.context == .transaction do throw "rollback handler outside an atomic block"
    modify fun use => {use with outcomes := reason.id :: use.outcomes}
    return .rollback reason (← flow symbols {} (sites.child 0) handler)
  | .fetch name q args next => do
    if scope.context != .request || !Get.validPartition name || (scope.bags.map Prod.fst).contains name then
      throw s!"invalid query binding '{name}'"
    let target ← atStatement sites <| ofExcept (catalogSymbol q >>= resolve symbols)
    let (values, _) ← atStatement sites (arguments args)
    let tail ← flow symbols {scope with bags := (name, target) :: scope.bags} (sites.child 0) next
    return .fetch name target values tail
  | .nonempty name q empty next => do
    atStatement sites (checkResult symbols scope name q)
    modify fun s => {s with outcomes := empty.id :: s.outcomes}
    return .nonempty name empty (← flow symbols scope (sites.child 0) next)
  | .one name q empty multiple next => do
    atStatement sites (checkResult symbols scope name q)
    -- Only the success input includes the row. Every arm must terminate
    -- locally and cannot introduce a second capture or transaction.
    let localScope : Scope := {context := .singleton}
    return .one name (← flow symbols localScope (sites.child 0) empty) (← flow symbols localScope (sites.child 1) multiple)
      (← flow symbols localScope (sites.child 2) next)
  | .forEach name q policy action next => do
    atStatement sites (checkResult symbols scope name q)
    let policy ← ofExcept policy.lower
    let context := match policy, action with
      | .partitioned .., .invokeProcess .. => Context.partitionChild
      | .sequential, _ => .iteration
      | _, _ => .parallelRow
    let body ← flow symbols {context} (sites.child 0) action
    return .forEach name policy body (← flow symbols scope (sites.child 1) next)
  | .invokeProcess (params := params) (out := out) ref entry labels block args accepted rejected next => do
    unless scope.context == .partitionChild && (next matches .advance) do
      throw "require child must be the only statement in a partitioned parallel for"
    -- Compare the full referenced definition after all workflow declarations
    -- have been collected. Its private fields never enter the parent's scope.
    let (child, uses) ← ofExcept ((flow symbols {} .empty entry).run {owner := ref.id})
    unless uses.children.isEmpty do throw "nested child workflows are unsupported"
    let continuations ← (List.finRange labels.length).mapM fun i => do
      let (body, usage) ← ofExcept ((flow symbols {} .empty (block i)).run {owner := ref.id})
      unless usage.children.isEmpty do throw "nested child workflows are unsupported"
      pure (labels[i], body)
    let blocks := continuations.mergeSort (fun a b => a.1 ≤ b.1)
    let model ← ofExcept (definition params out child blocks .optional .continueAttempt none)
    let expected : Symbol := ⟨ref, .workflow model⟩
    modify fun s => {s with children := expected :: s.children, outcomes := rejected.id :: s.outcomes}
    return .invokeProcess ref (← arguments args).1 ⟨out, accepted⟩ rejected
  | .advance => do
    unless scope.context == .iteration || scope.context == .parallelRow || scope.context == .transaction do
      throw "advance outside iteration or transaction"
    return .advance
  | .done outcome => do
    modify fun use => { use with outcomes := outcome.id :: use.outcomes, completions := none :: use.completions }
    return .done outcome
  | .fail outcome => do
    modify fun use => { use with outcomes := outcome.id :: use.outcomes }
    return .fail outcome
  | .sendExchange target sender receiver fields args next reply => do
    unless scope.context == .request do throw "participant.invalidSendScope"
    unless args.length == fields.names.length do throw "participant.invalidArguments"
    let layout ← ofExcept (lowerWorkflowInput fields)
    modify fun s => {s with targets := next.target :: s.targets}
    let expectation ← match reply, next.output with
      | none, none => do
        modify fun s => {s with sends := next.target :: s.sends}
        pure none
      | some (ref, peer, owner, row, missed), some binding => do
        unless binding.schema == ref && binding.name != "input" && Get.validPartition binding.name &&
            sender == owner && receiver == peer do throw "participant.invalidReplyPort"
        modify fun s => {s with awaitsTurn := true, outcomes := missed.id :: s.outcomes}
        let port : IR.Process.ExchangePort := ⟨ref, peer, owner, ← ofExcept (lowerWorkflowInput row)⟩
        pure (some (port, missed))
      | _, _ => throw "participant.invalidReplyPort"
    return .sendExchange ⟨target, sender, receiver, layout⟩ (← boundArguments args fields) next expectation
  | .performInto action field name target missing => do
    unless scope.context == .request do throw "binding requires a serial continuation"
    unless Get.validPartition name && name != "input" do throw "invalid result binding"
    let linked ← atStatement sites (task symbols action)
    let schema ← match field, linked with
      | some column, _ => ofExcept (projectionSchema column action)
      | none, .evaluateRelation producer .. => do
        if let .read q .. := action then ofExcept (checkWorkflowInput q.result)
        pure producer
      | none, .invokeTransition producer .. => pure producer
      | _, _ => throw "expected point read or transition"
    modify fun s => {s with targets := target :: s.targets, outcomes := missing.id :: s.outcomes, completions := none :: s.completions}
    return .performInto linked field ⟨target, some ⟨name, schema⟩⟩ missing
  | .perform action yes no => do
    return .perform (← atStatement sites (task symbols action)) (← flow symbols scope (sites.child 0) yes)
      (← flow symbols scope (sites.child 1) no)
  | .boundChoice test yes no => do
    unless scope.context == .request do throw "bound condition requires a serial continuation"
    atStatement sites (checkExpression test)
    return .boundChoice test (← flow symbols scope (sites.child 0) yes)
      (← flow symbols scope (sites.child 1) no)
  | .choice test yes no => do
    return .choice (← atStatement sites (predicate test)) (← flow symbols scope (sites.child 0) yes)
      (← flow symbols scope (sites.child 1) no)
  | .matchText key pattern yes no => do
    return .matchText (← inputField key) pattern (← flow symbols scope (sites.child 0) yes)
      (← flow symbols scope (sites.child 1) no)
  | .parallel branches limits policy yes no => do
    modify fun s => {s with parallelWork := true}
    if scope.context == .parallelRow then throw "nested parallel work is unsupported"
    ofExcept (policy.check (branches.map (·.id)) limits)
    if let some edge := policy.onCancellation then
      modify fun s => {s with targets := edge.target :: s.targets}
    let mut linked : Array IR.Process.Branch := #[]
    for branch in branches.mergeSort (fun a b => a.id ≤ b.id) do
      if !Get.validPartition branch.id || branch.tasks.isEmpty ||
          branch.capacity.any (fun c => !(limits.capacityDomains.map Prod.fst).contains c) then
        throw s!"invalid fork branch '{branch.id}'"
      linked := linked.push ⟨branch.id, branch.capacity, ← atStatement sites (branch.tasks.mapM (task symbols))⟩
    return .fork linked.toList limits policy (← flow symbols scope (sites.child 0) yes)
      (← flow symbols scope (sites.child 1) no)
  | .scopedWork (n := n) group params out entry labels block name ok refused review withdraw => do
    if let some (.expr test, _) := withdraw then checkExpression test
    for i in List.finRange n do
      let g := group i
      for job in g.jobs do
        checkArguments (params i) job.arguments
        for (_, .expr term) in job.arguments do checkExpression term
      linkOwned (params i) (out i) g.process .required none (flow symbols {} .empty (entry i))
        (labels i) (fun j => flow symbols {} .empty (block i j))
    linkEffect input scope (.compensationScope name (List.ofFn group) ok refused review withdraw)
  | .projectedWork (n := n) job params out entry labels block mode ms ok bad => do
    let some layout := ok.reply? | throw "missing projection layout"
    ofExcept (checkReply IR.Process.replyDepth layout)
    for i in List.finRange n do
      let branch := job i
      checkArguments (params i) branch.job.arguments
      for (_, .expr term) in branch.job.arguments do checkExpression term
      checkResultProjection layout branch.projection
      linkOwned (params i) (out i) branch.process .required
        (some (branch.source.schema, branch.payload)) (flow symbols {} .empty (entry i))
        (labels i) (fun j => flow symbols {} .empty (block i j))
    linkEffect input scope (.forkProjected (List.ofFn job) mode ms ok bad)
  | .ownedWork (params := params) (out := out) entry labels block instruction => do
    let (target, durability) ← match instruction with
      | .forEachPartition work .. => pure (work.child.process,
          if labels.isEmpty then IR.Process.WorkflowDurability.optional else .required)
      | .forkOwned process _ jobs .. => do
        for job in jobs do checkArguments params job.arguments
        pure (process, .required)
      | .invokeOwned process _ _ _ args .. => do
        checkArguments params args
        pure (process, .required)
      | _ => throw "expected owned child instruction"
    let mut expectedResult := none
    if let .forkOwned _ _ _ _ _ done _ := instruction then
      if let some layout := done.reply? then
        let some binding := done.next.output | throw "missing winner binding"
        expectedResult := some (binding.schema, layout)
    if let .invokeOwned _ _ mapping _ _ _ routes := instruction then
      let some done := routes.find? (·.caseId == mapping.completed) | throw "missing completion"
      if let some layout := done.reply? then
        let some binding := done.next.output | throw "missing result binding"
        expectedResult := some (binding.schema, layout)
    linkOwned params out target durability expectedResult (flow symbols {} .empty entry)
      labels (fun i => flow symbols {} .empty (block i))
    linkEffect input scope instruction
  | .effect (.compensationScope ..) | .effect (.forkProjected ..) | .effect (.forkOwned ..) | .effect (.invokeOwned ..) => throw "child invocation requires a linked child definition"
  | .effect spec => linkEffect input scope spec

private def workflowSymbol (doc : IR.Process.Document) : Symbol :=
  ⟨doc.target, .workflow doc.definition⟩

private abbrev Debts := List (String × List IR.Process.Response)

-- Each alternative owns its obligations independently. A missing task result
-- can exit immediately, so a live obligation cannot cross that edge.
private def replyEdges (live : Debts) :
    IR.Process.Flow r → Except String (List (String × Debts))
  | .done _ | .fail _ | .advance => do
    unless live.isEmpty do throw "exit with undischarged reply obligation"
    return []
  | .choice _ yes no | .boundChoice _ yes no | .matchText _ _ yes no
  | .perform _ yes no => do
    return (← replyEdges live yes) ++ (← replyEdges live no)
  | .fork _ _ _ yes no => do
    unless live.isEmpty do throw "cannot fork a reply obligation"
    return (← replyEdges live yes) ++ (← replyEdges live no)
  | .sendExchange _ _ next _ => do
    unless live.isEmpty do throw "protocol send with outstanding reply obligation"
    return [(next.target, live)]
  | .performInto _ _ next _ => do
    unless live.isEmpty do throw "missing result can exit before reply"
    return [(next.target, live)]
  | .effect (.awaitMatch clauses _) => clauses.mapM fun c =>
    match c.source with
    | .inbound _ _ _ ticket responses => pure (c.next.target, (ticket, responses) :: live)
    | _ => pure (c.next.target, live)
  | .effect (.reply contract ticket payload next) => do
    let some choices := live.lookup ticket | throw "unavailable or discharged reply obligation"
    unless choices.any (·.contract == contract) && payload.fields.isEmpty && next.output.isNone do
      throw "unexpected reply contract or projection"
    return [(next.target, live.filter (·.1 != ticket))]
  | .effect e => do
    unless live.isEmpty || (e matches .timer ..) || (e matches .durableCut ..) do
      throw "external work cannot take ownership of a pending reply"
    return (← e.edges).map fun k => (k.target, live)
  | _ => throw "expected finite serial reply flow"

private def checkReplies (entry : IR.Process.Flow r) (blocks : List (String × IR.Process.Flow r)) :
    Except String Unit := do
  let mut pending ← replyEdges [] entry
  let mut seen : Std.TreeSet String := {}
  for _ in [:blocks.length] do
    let (label, live) :: rest := pending | break
    if seen.contains label then throw "cyclic or shared reply continuation"
    seen := seen.insert label
    let some block := blocks.lookup label | throw "unknown reply continuation"
    pending := (← replyEdges live block) ++ rest
  unless pending.isEmpty && seen.size == blocks.length do throw "invalid reply flow"

-- A durable receiver also exposes its immutable text keys to participant
-- correlation. A binding is separately linked and need not exist locally.
private def correlationKeys : Shape → List String
  | .nil => []
  | .field name (.scalar .text) tail => name :: correlationKeys tail
  | .field _ _ tail => correlationKeys tail

-- The normal edge of a corrective request cannot be reached while cancelling.
-- Its recovery edges are separate roots and must satisfy the same restrictions.
private def checkRecovery (blocks : List (String × IR.Process.Flow r)) :
    IR.Process.Flow r → Except String Unit
  | .done _ | .fail _ => pure ()
  | .choice _ yes no | .boundChoice _ yes no | .matchText _ _ yes no => do
    checkRecovery blocks yes
    checkRecovery blocks no
  | .effect (.exchange _ _ _ _ _ expired branches) => do
    unless branches.all (·.onCancellation.isSome) do throw "correction needs cancellation coverage"
    let some (.fail _) := blocks.lookup expired.target | throw "corrective timeout must abort"
  | _ => throw "expected a cancellation decision, correction or exit"

-- Preserve the exact coverage checks, but report the difference in declaration
-- order. Successful linking does not build a diagnostic or a second symbol table.
private def checkCoverage (w : Workflow input result) (kind : String)
    (declared observed : List String) : Except String Unit := do
  let used := observed.eraseDups
  if declared.mergeSort == used.mergeSort then return
  let missing := declared.filter (!used.contains ·)
  let extra := used.filter (!declared.contains ·)
  let reason := if missing.isEmpty && extra.isEmpty then "duplicate declarations"
    else String.intercalate ", " <|
      (if missing.isEmpty then [] else [s!"unused {missing}"]) ++
      (if extra.isEmpty then [] else [s!"undeclared {extra}"])
  throw s!"{w.source} {w.id}@{w.revision} [workflow.{kind}] {kind} mismatch, {reason}"

private def checkEventScope (label : String) (branches : List IR.Process.ScheduledBranch)
    (limits : IR.Process.WorkLimits) (p : IR.Process.JoinPolicy)
    (handlers : List (String × IR.Process.HandlerMode)) (blocks : List (String × IR.Process.Flow r)) :
    Except String (List String) := do
  let ids := branches.map (·.id)
  let names := handlers.map Prod.fst
  unless names.eraseDups.length == names.length && names.length + 1 == ids.length &&
      names.all ids.contains && p.failure == .failFast && p.cancellation == .awaitRemaining &&
      p.order == .branchIdentity && p.onCancellation.isNone && p.winners.isNone &&
      limits.minimumParallelism == ids.length && limits.maximumStartsPerActivation == ids.length &&
      limits.maximumParallelism == ids.length && limits.maximumItems == ids.length &&
      branches.all (fun b => b.entry.output.isNone && b.capacity.isNone) &&
      limits.capacityDomains.isEmpty do throw "invalid durable event scope"
  IR.Process.EventScope.members label branches handlers blocks

private def lowerWorkflow (symbols : Symbols) :
    Workflow.Packed → Except String (IR.Process.Document × List Symbol)
  | .pack (input := input) (result := result) w => do
    w.checkScopes
    let labels := w.continuations.map Prod.fst
    unless labels.all Get.validPartition && labels.eraseDups.length == labels.length do
      throw s!"{w.id}: invalid or duplicate continuation"
    let (entry, initial) ← (flow symbols {} w.sites w.body).run
      {owner := s!"{w.id}@{w.revision}", declaration := w.source}
    let mut use := initial
    let mut graph : Std.TreeMap String (List String) := {}
    let mut joins : Std.TreeMap String IR.Process.JoinPolicy := {}
    let mut blocks : Array (String × IR.Process.Flow result) := #[]
    for (label, b) in w.continuations.mergeSort (fun a b => a.1 ≤ b.1) do
      let (block, state) ← (flow symbols {} (w.continuationSites.getD label .empty) b).run {use with targets := []}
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
    let mut privateLabels := []
    for (label, branches, limits) in use.forks do
      let some p := joins[label]? | throw s!"{w.id}: missing or shared join '{label}'"
      let ids := branches.map (·.id)
      if let .eventScope handlers := p.mode then
        ({p with mode := .any} : IR.Process.JoinPolicy).check ids limits
        unless w.durability == .required && w.recovery != .restartAttempt && w.atomicIsolation?.isNone do
          throw "event scope requires durable continue-attempt recovery"
        let owns := fun (b : IR.Process.Flow result) => match b with
          | .effect (.fork _ _ join) => join == label
          | _ => false
        unless owns entry || blocks.any (fun (_, b) => owns b) do
          throw "event scope requires its own block"
        let members ← checkEventScope label branches limits p handlers blocks.toList
        -- The only incoming edges are branch starts and internal transfers.
        let incoming := use.targets.filter fun t => t == label || members.contains t
        let internal := members.flatMap fun name => graph.getD name []
        if incoming.length != internal.length + branches.length then
          throw "external transfer into an event scope"
        if members.any privateLabels.contains then throw "shared event scope continuation"
        privateLabels := members ++ privateLabels
      else p.check ids limits
      joins := joins.erase label
    unless joins.isEmpty do throw s!"{w.id}: join without fork"
    let scopedWaits := blocks.filter fun (label, b) =>
      privateLabels.contains label && match b with
        | .effect op => op.requiresScope
        | _ => false
    if use.undated != scopedWaits.size then throw "typed waits outside an event scope require a timer"
    if let some f := w.finalizer then
      let _ ← (IR.Process.Effect.cancellationFinalizer f).edges
    let externallyUsed := if use.receives && w.durability == .required then correlationKeys input.shape else []
    if let some field := input.shape.names.find? (!Get.validPartition ·) then
      throw s!"{w.source} {w.id}@{w.revision} [workflow.inputs] Invalid input name '{field}'"
    checkCoverage w "inputs" input.shape.names (use.keys ++ externallyUsed)
    checkCoverage w "outcomes" (result.cases.map Prod.fst) use.outcomes
    for target in use.sends do
      unless blocks.any (fun (label, block) => label == target && (block matches .done _)) do
        throw "participant.expectedReturn"
    if (use.awaitsTurn || !use.sends.isEmpty) && (w.durability != .required || w.recovery == .restartAttempt ||
        w.atomicIsolation?.isSome) then throw "participant.requiresJournal"
    if let first :: rest := use.completions then
      unless rest.all (· == first) do throw "inconsistent workflow completion contracts"
      if first.isSome && (w.durability != .required || w.recovery == .restartAttempt) then
        throw "record results require a durable continue-attempt child"
    if !use.cancellationRoots.isEmpty && (w.finalizer.isSome || w.durability != .required ||
        w.recovery == .restartAttempt || w.atomicIsolation?.isSome || !use.children.isEmpty ||
        use.parallelWork || !use.forks.isEmpty) then
      throw "receipt cancellation requires a serial durable process without children or a finalizer"
    for root in use.cancellationRoots do
      let some recovery := blocks.toList.lookup root | throw "missing cancellation route"
      checkRecovery blocks.toList recovery
    if use.replies || !use.tickets.isEmpty || !use.cancellationRoots.isEmpty then
      checkReplies entry blocks.toList
    let body ← definition input result entry blocks.toList w.durability w.recovery w.finalizer w.atomicIsolation?
    if let some timeout := w.finalizerTimeoutMs? then
      let some child := w.finalizer | throw "missing cancellation finalizer"
      unless w.durability == .required && w.recovery != .restartAttempt &&
          child.cancellation == .propagate && timeout > 0 && timeout ≤ IR.Process.maxFinalizerMs do
        throw s!"expected durable cancellation with a deadline from 1 to {IR.Process.maxFinalizerMs} ms"
    else if w.finalizer.isSome && w.durability == .required then
      throw "durable cancellation finalizer requires a deadline"
    return (⟨⟨w.id, w.revision⟩, w.source, {body with finalizerTimeoutMs := w.finalizerTimeoutMs?}⟩, use.children)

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

private def handlerOperation (table : Symbols) (handler : Handler) (options : α) :
    Except String (IR.Application.Operation α) := do
  let sym ← match handler with
    | .catalog q => catalogSymbol q
    | .query q => querySymbol q
    | .mutation (.command op) => commandSymbol op
    | .mutation (.create c) => createSymbol c
    | .mutation (.workflow w) => do
      let (doc, children) ← lowerWorkflow table w
      checkChildren table children
      pure (workflowSymbol doc)
  let target ← resolve table sym
  return match sym.definition with
    | .query _ => .read target
    | .catalog _ => .catalog target
    | .command .. => .command target options
    | .create _ => .create target
    | .workflow _ => .workflow target

-- Compare the full typed declarations through the same linker used for
-- private workflow calls. Service membership never expands the symbol table.
private def serviceOperation (table : Symbols) : Service.Operation →
    Except String (String × IR.Application.ServiceCall)
  | .invoke id handler => do
    return (id, .invoke (← handlerOperation table handler ()).target)
  | .decision id op => do
    return (id, .decision (← resolve table (← commandSymbol op)))
  | .action op => do
    if op.command.createIfAbsent.isSome then throw s!"{op.id}: expected a present subject"
    return (op.id, .action (← resolve table (← commandSymbol op.command))
      (← resolve table (← querySymbol op.query)))
  | .transaction op => do
    unless op.process.atomicIsolation?.isSome do throw s!"{op.id}: expected a whole atomic workflow"
    let w ← handlerOperation table (.mutation (.workflow (.pack op.process))) ()
    return (op.id, .transaction w.target (← resolve table (← catalogSymbol op.query)))
  | .view id q => do
    return (id, .view (← resolve table (← catalogSymbol q)))
  | .admit id w => do
    return (id, .admit (← handlerOperation table (.mutation (.workflow (.pack w))) ()).target)

private def linkService (table : Symbols) (service : Service) :
    Except String IR.Application.ServiceDefinition := do
  unless !service.id.trimAscii.isEmpty && 0 < service.revision && service.revision < 2^53 &&
      !service.operations.isEmpty do throw "expected a named versioned service with operations"
  let mut members := ({} : Std.TreeMap String IR.Application.ServiceCall)
  for op in service.operations do
    let (id, call) ← serviceOperation table op
    if !Get.validPartition id || members.contains id then
      throw s!"{service.id}: invalid or duplicate service member '{id}'"
    members := members.insert id call
  return ⟨⟨service.id, service.revision⟩, members.toList⟩

-- A bound operation must have exactly the declared invocation and result.
-- The original HTTP helpers can still be used when the match is unique.
private def checkMember (service? : Option IR.Application.ServiceDefinition)
    (index : Std.TreeMap IR.Application.ServiceCall String)
    (entry : Endpoint) (endpoint : IR.Application.Endpoint) : Except String Unit := do
  let expected := match entry with
    | .action _ _ _ _ _ _ _ id | .transaction _ _ _ _ _ _ id => id
    | _ => none
  let some service := service? | do
    if let some id := expected then throw s!"{id}: missing service declaration"
    return
  let some call := endpoint.serviceCall
    | throw "deployment-only bindings require a separate application in the service profile"
  unless index[call]?.any (fun id => expected.all (· == id)) do
    throw s!"{service.target.id}: undeclared service operation for '{endpoint.target.id}'"

/-- Check ambiguity before solver calls. An ID segment can overlap a
literal only if that literal is a valid entity key. -/
def IR.Application.Segment.overlaps (opaqueKeys : Bool) : List IR.Application.Segment → List IR.Application.Segment → Bool
  | [], [] => true
  | x :: xs, y :: ys =>
    let compatible := match x, y with
      | .literal a, .literal b => a == b
      | .literal value, _ | _, .literal value => Get.validPartition value || (opaqueKeys && !value.isEmpty)
      | _, _ => true
    compatible && overlaps opaqueKeys xs ys
  | _, _ => false

private def checkStatuses (id : String) (pairs : List (String × Nat)) :
    Except String (List IR.Application.Status) :=
  pairs.mapM fun (name, code) => do
    if h : IR.Application.Status.supported code then return ⟨name, code, h⟩
    else throw s!"{id}: invalid HTTP status {code} for '{name}'"

private def closedStatuses (id : String) (table : ClosedResponses schema) :
    Except String (List IR.Application.Status) :=
  checkStatuses id (table.entries.map fun (c, n) => (c.id, n))

private def decisionStatuses (sym : Symbol) : (o : Contract) → Responses o → Except String (List IR.Application.Status)
  | .scalar .text, table => do
    let .command model _ := sym.definition | throw "expected command"
    unless model.outcomeIds == table.map Prod.fst do
      throw s!"{sym.target.id}: expected one status per distinct guard and return outcome in order"
    checkStatuses sym.target.id table
  | .scalar (.enumeration _), table => closedStatuses sym.target.id table
  | .scalar .integer, impossible | .scalar .flag, impossible
  | .object _, impossible | .nullable _, impossible | .optional _, impossible | .collection _, impossible => nomatch impossible

private def statuses : (h : Handler) → h.Responses → Except String (List IR.Application.Status)
  | .mutation (.command op), table => closedStatuses op.id table
  | .catalog _, _ | .query _, _ | .mutation (.create _), _ | .mutation (.workflow _), _ => pure []

-- Projected commands expose a row only on success. Check all exits, even
-- the branches that cannot be reached from the example seeds.
private def checkProjection (sym : Symbol) (codes : List IR.Application.Status) : Except String Unit := do
  let .command model _ := sym.definition | throw "expected command"
  let hasClass := fun id category => codes.any fun s => s.outcome == id && s.code / 100 == category
  unless model.guards.all (fun (_, outcome) => hasClass outcome.id 4) &&
      model.body.exits.all (fun id => hasClass id 2) do
    throw s!"{sym.target.id}: projected commands require 2xx success and 4xx rejection"

private def http (name path : String) (op : IR.Application.Operation IR.Application.HttpCommand)
    (partitioned : Bool := false) : Except String IR.Application.Endpoint := do
  let segments := IR.Application.Segment.parse path
  let valid := match op with
    | .read _ | .command .. => IR.Application.Segment.validKey segments partitioned
    | .catalog _ | .create _ | .workflow _ =>
      segments.head? == some (.literal "") && (segments.drop 1).all fun
        | .literal value => Get.validPartition value
        | _ => false
  if name.isEmpty || !valid then throw s!"invalid HTTP binding '{name}' at '{path}'"
  return .http ⟨name, segments, op⟩

private def viewFields (name : String) (p : RecordProjection row) (reserved : List String := []) :
    Except String (List (String × IR.Selector)) := do
  (p.checkLabels reserved).mapError fun reason => s!"{name}: {reason}"
  return p.fields.map fun field => (field.label, IR.Selector.lower field.source)

/-- Resolve selectors, output labels and budgets once for both stored and live results. -/
def OrderedView.lowerPolicy {query : CatalogQuery db params root} (projection : OrderedView query)
    (name : String) (limits : ViewLimits EffectiveLimit) : Except String IR.Application.ViewPolicy := do
    if projection.columns.fields.isEmpty then throw s!"{name}: empty item projection"
    let parent ← projection.parent.mapM fun (label, fields) => do
      if label.isEmpty then throw s!"{name}: empty view collection label"
      return (label, ← viewFields name fields [label])
    if projection.take?.any (fun n => n == 0 || n > limits.maxRows.value) then
      throw s!"{name}: page size must be positive and fit the view limit"
    return ⟨projection.collection.segments, projection.orderBy.segments,
      ← viewFields name projection.columns, parent, limits.maxRows.value, limits.maxBytes.value,
      projection.descending?.map (·.segments), projection.take?⟩

/-- Resolve API scopes once, in declaration order. Keep one application-wide
route namespace. Only the effective numeric limits cross the wire. -/
private def Application.scopedEndpoints (app : Application) :
    Except String (Array (Endpoint × ViewLimits EffectiveLimit)) := do
  let base ← ViewLimits.framework.overlay app.defaults.viewLimits .application
  let mut names : Std.TreeSet String := {}
  let mut entries := #[]
  for api in app.apis do
    if api.name.trimAscii.isEmpty || names.contains api.name then
      throw s!"empty or duplicate API name '{api.name}'"
    names := names.insert api.name
    let inherited ← base.overlay api.defaults.viewLimits (.api api.name)
    for endpoint in api.endpoints do
      let effective ← match endpoint with
        | .grouped name _ _ limits | .view name _ _ limits => inherited.overlay limits (.endpoint name)
        | _ => pure inherited
      entries := entries.push (endpoint, effective)
  return entries

/-- Inspect effective limits and the winning source of each field without
running the host. This checks policy scopes only. Use checkLinks to validate
the full application, including route conflicts and target registration. -/
def Application.explainViewLimits (app : Application) (name : String) :
    Except String (ViewLimits EffectiveLimit) := do
  let mut found := none
  for (endpoint, limits) in ← app.scopedEndpoints do
    if let some key := (match endpoint with
      | .grouped key .. | .view key .. => some key
      | _ => none) then
      if key == name then
        if found.isSome then throw s!"ambiguous view '{name}'"
        found := some limits
  let some limits := found | throw s!"unknown view '{name}'"
  return limits

private def binding (table : Symbols) (limits : ViewLimits EffectiveLimit) : Endpoint → Except String IR.Application.Endpoint
  | .grouped (query := query) name path view _ => do
    unless Get.validPartition name && Get.validPath path && !path.contains "//" &&
        !path.endsWith "/" && !view.collection.isEmpty && !view.columns.fields.isEmpty &&
        !view.header.fields.isEmpty && view.take > 0 && view.take <= limits.maxRows.value do
      throw s!"{name}: invalid grouped view or bounds"
    let doc ← query.lower
    unless doc.definition.params matches .field _ (.scalar .text) .nil do
      throw s!"{name}: expected one text parameter"
    if table.contains doc.target.id then throw s!"{name}: ambiguous query identity"
    return .grouped ⟨name, path, view.key.segments, view.descending.segments, view.visible.segments,
      ← viewFields name view.header [view.collection], view.collection, view.orderBy.segments,
      ← viewFields name view.columns, view.take, limits.maxRows.value, limits.maxBytes.value⟩ doc
  | .correction name base source keys field label minimum maximum => do
    let names := keys.map fun k => k.directName.getD ""
    unless Get.validPartition name && base.startsWith "/" &&
        ((base.splitOn "/").drop 1).all Get.validPartition && Get.validPartition label &&
        !names.isEmpty && !names.contains "" && names.eraseDups == names &&
        minimum >= -9007199254740991 && minimum <= maximum && maximum <= 9007199254740991 do
      throw s!"{name}: invalid correction route, keys or integer range"
    let some column := field.directName | throw s!"{name}: expected direct integer field"
    return .correction ⟨name, base, ⟨source.id, source.revision⟩, names, column, label, minimum, maximum⟩
  | .streamGet name path view => do
    unless Get.validPartition name && path.startsWith "/" &&
        ((path.splitOn "/").drop 1).all Get.validPartition do
      throw s!"{name}: expected static stream collection path"
    if table.contains view.target.id then throw s!"{name}: ambiguous stream identity"
    return .streamGet name path view
  | .materialized name path stored => do
    unless Get.validPartition name && Get.validPath path && !path.contains "//" && !path.endsWith "/" do
      throw s!"{name}: expected one materialized ID in '{path}'"
    let m ← IR.Materialization.lower stored
    if table.contains m.projection.target.id then
      let _ ← resolve table ⟨m.projection.target, .query m.projection⟩
    return .materialized name path m
  | .view name path projection _ => do
    let op ← handlerOperation table (.catalog projection.query) ()
    unless Get.validPartition name && Get.validPath path && !path.contains "//" do
      throw s!"{name}: expected one view ID in '{path}'"
    return .view name path op.target (← projection.lowerPolicy name limits)
  | .transaction name method path process responses query _ => do
    process.checkTransaction method responses
    unless Get.validPartition name && Get.validPath path && !path.contains "//" do
      throw s!"{name}: expected one transaction ID in '{path}'"
    let op ← handlerOperation table (.mutation (.workflow (.pack process))) ()
    let projection ← resolve table (← catalogSymbol query)
    let codes ← checkStatuses name (responses.entries.map fun (c, n) => (c.wire, n))
    unless codes.all (fun s => s.code == 200 || (400 ≤ s.code && s.code < 500)) do
      throw s!"{name}: expected 200 or a client error for each transaction outcome"
    return .transaction name method path op.target codes projection
  | .asyncWorkflow (input := input) (result := result) name path process policy => do
    let ⟨identity, pollName, pollPath, status⟩ := policy
    let op ← handlerOperation table (.mutation (.workflow (.pack process))) ()
    let target := op.target
    discard <| http name path (.workflow target)
    unless Get.validPartition name && Get.validPartition pollName do
      throw s!"{name}: invalid workflow HTTP method name"
    unless Get.validPartition identity && !input.shape.names.contains identity do
      throw s!"{name}: expected a separate request identity field"
    unless !pollName.isEmpty && Get.validPath pollPath && !pollPath.contains "//" do
      throw s!"{name}: expected one polling ID in '{pollPath}'"
    let results := (List.finRange result.cases.length).map fun i =>
      let c : Case result := ⟨i⟩
      (c.wire, status c)
    if results.any (fun (_, s) => s.any (·.trimAscii.isEmpty)) then
      throw s!"{name}: empty public workflow status"
    return .admission name path target ⟨identity, pollName, pollPath, results⟩
  | .decision (root := root) (outcome := outcome) name path op responses => do
    let sym ← commandSymbol op
    let target ← resolve table sym
    let codes ← decisionStatuses sym outcome responses
    http name path (.command target ⟨.decision, codes⟩) (partitioned := root matches .declared ..)
  | .projected name path op responses query => do
    let sym ← commandSymbol op
    let target ← resolve table sym
    let projection ← resolve table (← querySymbol query)
    let codes ← closedStatuses op.id responses
    checkProjection sym codes
    http name path (.command target ⟨.projected projection, codes⟩)
  | .action (cmd := cmd) name path op input responses query errors _ => do
    let sym ← commandSymbol op
    let target ← resolve table sym
    if op.createIfAbsent.isSome then throw s!"{name}: an HTTP action requires a present subject"
    let projection ← resolve table (← querySymbol query)
    let codes ← closedStatuses op.id responses
    checkProjection sym codes
    let body : IR.Application.RequestBody ← match input with
      | .json => pure .json
      | .fixed value => do
        unless (op.input.violations value).isEmpty do throw s!"{name}: invalid fixed command"
        pure (.fixed (encode cmd.shape value))
    http name path (.command target ⟨.action projection body errors, codes⟩)
  | .jsonLines method handler => do
    if method.isEmpty then throw "empty JSON Lines method"
    return .jsonLines method (← handlerOperation table handler ())
  | .http name path handler responses => do
    let options : IR.Application.HttpCommand := ⟨.standard, ← statuses handler responses⟩
    let op ← handlerOperation table handler options
    http name path op

/-- Route footprints for collision detection, including generated poll endpoints.
A correction reserves its GET path for both GET and PUT. -/
def IR.Application.Endpoint.routes (endpoint : IR.Application.Endpoint) : List (String × IR.Application.Method × String × List IR.Application.Segment) := match endpoint with
      | .grouped p _ =>
        let detail := p.path ++ "/{id}"
        [(p.name, .get, p.path, IR.Application.Segment.parse p.path),
         (p.name ++ "-detail", .get, detail, IR.Application.Segment.parse detail)]
      | .correction c =>
        let path := c.base ++ String.join (c.keys.map fun _ => "/{id}")
        [(c.name, .get, path, IR.Application.Segment.parse path)]
      | .http route => [(route.name, route.method, route.path, route.segments)]
      | .transaction name method path .. => [(name, method, path, IR.Application.Segment.parse path)]
      | .streamGet name path .. | .materialized name path .. | .view name path .. => [(name, .get, path, IR.Application.Segment.parse path)]
      | .admission name path _ policy =>
        [(name, .post, path, IR.Application.Segment.parse path),
         (policy.pollName, .get, policy.pollPath, IR.Application.Segment.parse policy.pollPath)]
      | .jsonLines .. => []

private def bindings (opaqueKeys : Bool) (table : Symbols)
    (service? : Option IR.Application.ServiceDefinition)
    (entries : Array (Endpoint × ViewLimits EffectiveLimit)) :
    Except String (Array IR.Application.Endpoint) := do
  let mut index := ({} : Std.TreeMap IR.Application.ServiceCall String)
  if let some service := service? then
    for (id, call) in service.operations do
      if let some other := index[call]? then
        throw s!"{service.target.id}: ambiguous service operations '{other}' and '{id}'"
      index := index.insert call id
  let mut routes : List (String × IR.Application.Method × List IR.Application.Segment × Bool) := []
  let mut methods : Std.TreeSet String := {}
  let mut result := #[]
  for (entry, limits) in entries do
    let endpoint ← binding table limits entry
    checkMember service? index entry endpoint
    let reserved := endpoint matches .correction ..
    for (name, verb, path, parts) in endpoint.routes do
      if routes.any (fun (other, method, segments, paired) => other == name ||
          ((reserved || paired || method == verb) && IR.Application.Segment.overlaps opaqueKeys segments parts)) then
        throw s!"duplicate name or ambiguous route '{name}' at '{path}'"
      routes := (name, verb, parts, reserved) :: routes
    match endpoint with
    | .grouped .. | .correction .. | .http .. | .streamGet .. | .materialized .. | .view .. | .transaction .. | .admission .. => pure ()
    | .jsonLines method _ =>
      if methods.contains method then throw s!"duplicate JSON Lines method '{method}'"
      methods := methods.insert method
    result := result.push endpoint
  -- The journal stores the binding, including when no line method exists.
  -- Check the entire method namespace so declaration order cannot hide a collision.
  for endpoint in result do
    if let .admission name _ _ _ := endpoint then
      if methods.contains ("http:" ++ name) then
        throw s!"{name}: reserved workflow dispatch key 'http:{name}'"
  return result

-- Check shared enum contracts across independently lowered commands and
-- catalog queries. Keep each command's own closure for standalone admission.
private def mergeEnums (catalog localEnums : Std.TreeMap String EnumSchema) :
    Except String (Std.TreeMap String EnumSchema) := do
  let (_, merged) ← (localEnums.toList.forM fun (_, e) => IR.useEnum e).run catalog
  return merged

/-- Also check private references against the exact same symbol table as
public handlers. Checking a dependency does not expose a new endpoint. -/
def Application.lowerChecking (app : Application) (privateRefs : List Handler) :
    Except String IR.Application.Definition := do
  let entries ← app.scopedEndpoints
  if app.id.isEmpty || app.revision == 0 || app.revision >= 2^53 ||
      (app.entities.isEmpty && app.queries.isEmpty) || (entries.isEmpty && privateRefs.isEmpty && app.service?.isNone) then
    throw "expected a named, versioned application with entities or queries and a service or endpoints"
  if app.entities.isEmpty && app.repository.receipts then
    throw "state and receipt publication requires an entity"
  let mut result := ({} : Symbols)
  let mut roots : Std.TreeSet String := {}
  let mut contracts : Std.TreeMap String IR.EntityContract := {}
  let mut entities := #[]
  let mut enums := ({} : Std.TreeMap String EnumSchema)
  let mut events := ({} : Std.TreeMap String EventContract)
  let mut refinements := ({} : Std.TreeMap String Refinement)
  for group in app.entities do
    if roots.contains group.root.id then throw s!"duplicate entity '{group.root.id}'"
    roots := roots.insert group.root.id
    if group.transitions.isEmpty then throw s!"{group.root.id}: expected at least one transition. For an external read-only source, use catalog and readTable without adding it to Application.entities."
    let (d, stateEnums) ← (group.lowerState app.partition).run {}
    let mut transitions := #[]
    contracts ← d.register contracts
    refinements ← d.root.schema.register refinements
    for c in d.creates do result ← register result ⟨c.target, .create c⟩
    for .pack op in group.transitions do
      if op.source.isEmpty then throw s!"{op.id}: missing transition source"
      let (doc, localEnums) ← (op.lowerIn.run stateEnums).mapError fun err => s!"{op.source}: {err}"
      if let .closed (.named specs) _ := doc.definition.outputs then
        for spec in specs do
          if let some old := events[spec.id]? then
            unless old == spec do throw s!"{op.source}: conflicting event contract {spec.id}"
          events := events.insert spec.id spec
      enums ← mergeEnums enums localEnums
      let initial ← op.createIfAbsent.mapM (initialDefinition group.root.owner)
      let subject : Option IR.Application.SubjectCondition ← match initial with
        | none => pure (if app.repository.receipts then some .present else none)
        | some c => do
          unless app.repository.receipts do
            throw s!"{op.id}: creation requires atomic state and receipt publication"
          let target ← resolve result ⟨c.target, .create c⟩
          pure (some (.absent target))
      transitions := transitions.push (⟨doc, localEnums, (Arithmetic.safety op.action).isSome, subject⟩ :
        IR.Application.LinkedCommand)
      refinements ← doc.definition.input.register refinements
      result ← register result ⟨doc.target, .command doc.definition initial⟩
    for q in d.queries do result ← register result ⟨q.target, .query q⟩
    if group.concurrency == .serialized && !app.repository.receipts then
      throw s!"{group.root.id}: serialized commands require a receipt repository"
    entities := entities.push (⟨d, transitions, group.concurrency⟩ : IR.Application.Module)
  let mut queries := #[]
  for .pack q in app.queries do
    let doc ← q.lower
    enums ← mergeEnums enums doc.definition.enums
    for source in doc.definition.sources do
      contracts ← source.register contracts
    result ← register result (queryDocumentSymbol doc)
    queries := queries.push doc
  let mut workflows := #[]
  let mut dependencies := []
  for w in app.workflows do
    let (doc, children) ← lowerWorkflow result w
    if (doc.definition.atomicIsolation.isSome || doc.definition.entry.hasScopes) && !app.repository.receipts then
      throw s!"{doc.target.id}: atomic workflow requires a transaction-capable receipt repository"
    let (_, merged) ← (IR.useEnum doc.definition.result).run enums
    enums := merged
    refinements ← doc.definition.input.register refinements
    dependencies := children ++ dependencies
    result ← register result (workflowSymbol doc)
    workflows := workflows.push doc
  checkChildren result dependencies
  for ref in privateRefs do discard (handlerOperation result ref ())
  if !app.repository.receipts && entries.any (·.1 matches .transaction ..) then
    throw "HTTP transactions require a receipt repository"
  if !app.repository.receipts && entries.any (·.1 matches .asyncWorkflow ..) then
    throw "workflow HTTP admission requires a receipt repository"
  if !app.repository.receipts && entries.any (fun e => (e.1 matches .materialized ..) || (e.1 matches .streamGet ..)) then
    throw "materialized reads require a receipt repository"
  if !app.repository.receipts && entries.any (·.1 matches .view ..) then
    throw "HTTP views require a receipt repository"
  if !app.repository.receipts && entries.any (·.1 matches .action ..) then
    throw "HTTP actions require a receipt repository"
  let service? ← app.service?.mapM (linkService result)
  return ⟨⟨app.id, app.revision⟩, app.partition, app.repository, entities, queries, workflows,
    ← bindings app.repository.receipts result service? entries, service?⟩

/-- Resolve and validate the complete application without invoking a solver,
encoding the result or starting a host. Only explicitly bound targets are public. -/
def Application.lower (app : Application) : Except String IR.Application.Definition :=
  app.lowerChecking []

/-- Check exact declarations, seeds, initializers, workflow contracts and
route conflicts without a solver. Export additionally verifies transitions.
The host still admits the resulting artifact. -/
def Application.checkLinks (app : Application) : Except String Unit := do
  let _ ← app.lower
  return ()

/-- Inspect linked entity definitions in application order. Every shared
entity ID resolves to one exact contract across roots, links and query sources. -/
def Application.entityDefinitions (app : Application) : Except String (Array IR.EntityDefinition) := do
  return (← app.lower).entities.map (·.state)

/-- Inspect catalog queries in application order with their declaration
locations. Endpoint and workflow references compare semantic definitions. -/
def Application.queryDefinitions (app : Application) : Except String (Array IR.Query.Document) := do
  return (← app.lower).queries

/-- Inspect linked process definitions in application order, before encoding.
This performs the same local contract, link and route checks as export. -/
def Application.processDefinitions (app : Application) : Except String (Array IR.Process.Document) := do
  return (← app.lower).workflows

end Cohesive.Portable
