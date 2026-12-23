import Cohesive.Portable.Computation

/-!
# Static interactions

A read-only interpretation of the linked definitions. An edge means that a site
exists, even on a conditional or compensation path. It says nothing about how
often it runs, whether the host supports it, or which provider implements it.
-/
namespace Cohesive.Portable
open IR

namespace InteractionGraph

/-- An address in the linked body, relative to its owning document. Arms are
distinct even when both issue the same call. Task indices start at zero. -/
inductive Step where
  /-- Enter a named resumption block. -/
  | continuation (label : String)
  /-- Continue the enclosing sequence. -/
  | next
  /-- Positive or successful arm. -/
  | yes
  /-- Negative or unsuccessful arm. -/
  | no
  /-- Empty case of a singleton selection. -/
  | empty
  /-- Multiple rows in a singleton selection. -/
  | many
  /-- Transaction, saga step or iteration body. -/
  | body
  /-- Compensation of a committed step. -/
  | undo
  /-- Rollback handler. -/
  | rollback
  /-- Input of a unary relational operator. -/
  | input
  /-- Left operand of a join. -/
  | left
  /-- Right operand of a join. -/
  | right
  /-- Outer input of a correlated binding. -/
  | outer
  /-- Named nested relation. -/
  | subquery (name : String)
  /-- A particular task in a named parallel branch. -/
  | branch (id : String) (index : Nat)
  /-- An instruction for the scheduler, with contracts checked by the target. -/
  | adapter
  /-- One incoming alternative in a wait. -/
  | clause (id : String)
  /-- Child responsible for cancellation cleanup. -/
  | finalizer
  deriving BEq, Lean.ToJson

/-- Logical uses. Provider-facing instructions retain their exact contracts
and response routes. A consumer may restrict a publication to one producer. -/
inductive Use where
  /-- Entity to locally defined operation. -/
  | owns
  /-- Workflow to query or query to scanned entity. -/
  | reads
  /-- Structured invocation or scheduler transition request. -/
  | calls
  /-- Scheduled child with its explicit protocol and lifecycle role. -/
  | child (protocol : Process.Child) (purpose : Process.Purpose)
  /-- Declared cancellation handler. -/
  | cleanup (protocol : Process.Child)
  /-- One possible event emission, in body order. -/
  | publishes
  /-- Outbound process request. -/
  | requests
  /-- Projected request payload delivered over a typed channel. -/
  | exchange (fields : Wire.Layout)
  /-- Return direction to a specific caller and outcome continuation. -/
  | outcome (route : Process.Outcome)
  /-- Stage a message through the admitting participant. -/
  | stages (port : Process.ExchangePort)
  /-- A response addressed to the exact occurrence of an outbound turn. -/
  | awaitsTurn (sent : Ref) (port : Process.ExchangePort) (next : Process.Continuation)
  /-- Signal a registered wait via an explicit address. -/
  | sends (address payload : Process.ValuePath)
  /-- An incoming contract that may resume the waiting process. -/
  | receivesMessage (binding : String) (fields : Wire.Layout) (request : Option (String × List Process.Response)) (resumeAt : Process.Continuation)
  /-- Legacy wait with an external payload declaration. -/
  | awaits (obligation : Option String) (resumeAt : Process.Continuation)
  /-- Response sent against an outstanding obligation. -/
  | replies (obligation : String)
  /-- Initiating command to request with its state visibility policy. -/
  | dispatch (settlement : Settlement)
  /-- Successful response to its private or named command. -/
  | success
  /-- Domain failure to its private or named command. -/
  | failure
  /-- Entity images to a shared update projection. -/
  | projects
  /-- Stream to consumer, optionally restricted to an exact producer. -/
  | subscribes (producer : Option Ref) (maintenance : Storage.Maintenance)
  /-- Route one exact stream to its relational computation. -/
  | receives (stream : Storage.Stream)
  /-- A flow invokes a pure row operator locally, without another delivery. -/
  | evaluates
  /-- Entity to a maintained point projection. -/
  | maintains (maintenance : Storage.Maintenance)
  deriving BEq, Lean.ToJson

/-- One directed use at one static site. Declaration source and structural
path are diagnostic provenance, never delivery IDs or transport addresses. -/
structure Edge where
  private mk ::
  /-- Logical source of this direction. -/
  origin : Node
  /-- Logical recipient or contract boundary. -/
  destination : Node
  /-- Semantics of this direction. -/
  use : Use
  /-- Owning declaration location when recorded by the linker. -/
  source : Option String
  /-- Outer-to-inner address within the declaration. -/
  path : List Step
  deriving BEq, Lean.ToJson

end InteractionGraph

/-- An inspection result scoped to an exact application revision. Edges follow
linked declaration order. A workflow with no interactions is still a vertex. -/
structure InteractionGraph where
  private mk ::
  /-- Owning application, before deployment fingerprinting. -/
  application : Ref
  /-- Distinct vertices in deterministic discovery order. -/
  nodes : Array InteractionGraph.Node
  /-- Ordered static sites, retaining multiplicity. -/
  edges : Array InteractionGraph.Edge
  /-- Interfaces of local computations, distinct from contract vertices. -/
  computations : Array InteractionGraph.Computation
  deriving BEq, Lean.ToJson

namespace InteractionGraph

/-- Resolve one exact computation. Protocol vertices alone have no implementation. -/
def computation? (g : InteractionGraph) (n : Node) := g.computations.find? (·.node == n)

/-- All possible uses leaving this exact node, including repeated call sites. -/
def outgoing (g : InteractionGraph) (n : Node) := g.edges.filter (·.origin == n)

/-- All possible uses entering this exact node. -/
def incoming (g : InteractionGraph) (n : Node) := g.edges.filter (·.destination == n)

private def entity : Subject → Node
  | .declared ref .. => .definition .entity ref
  | .external name => .external name

-- Accumulate paths backwards to share prefixes while traversing a tree.
private structure Site where
  source : Option String := none
  steps : List Step := []

private def Site.atStep (s : Site) (step : Step) : Site := { s with steps := step :: s.steps }

private abbrev Build := StateM (Array Edge)

private def Site.add (s : Site) (a : Node) (use : Use) (b : Node) : Build Unit :=
  modify (·.push ⟨a, b, use, s.source, s.steps.reverse⟩)

private def emissions (producer : Ref) (site : Site) : Transition.Body outputs → Build Unit
  | .ret _ => pure ()
  | .set _ next => emissions producer (site.atStep .next) next
  | .branch _ yes no => do
    emissions producer (site.atStep .yes) yes
    emissions producer (site.atStep .no) no
  | .emit intent next => do
    let target : Node := match intent with
      | .named event => .event event.contract
      | .text _ | .record _ => .anonymous producer
    site.add (.definition .transition producer) .publishes target
    emissions producer (site.atStep .next) next

private def task (caller : Node) (site : Site) : Process.Task → Build Unit
  | .someRows query _ => site.add caller .reads (.definition .query query)
  | .evaluateRelation query .. => site.add caller .reads (.definition .read query)
  | .invokeTransition op .. => site.add caller .calls (.definition .transition op)

private def child (caller : Node) (site : Site) (c : Process.Child) (purpose : Process.Purpose) :=
  site.add caller (.child c purpose) (.definition .workflow c.process)

-- Scheduled instructions can refer to adapter contracts outside the local
-- symbol table. Keep them distinct from statically linked structured calls.
private def effect (caller : Node) (site : Site) : Process.Effect → Build Unit
  | .invokeTransition op .. => site.add caller .calls (.definition .transition op)
  | .evaluateRelation query .. => site.add caller .reads (.definition .query query)
  | .exchange contract _ fields _ _ _ outcomes => do
    site.add caller (.exchange fields) (.request contract)
    for outcome in outcomes do
      if let some binding := outcome.next.output then
        site.add (.reply binding.schema) (.outcome outcome) caller
  | .request contract _ _ _ outcomes => do
    site.add caller .requests (.request contract)
    for outcome in outcomes do
      site.add (.request contract) (.outcome outcome) caller
  | .emitEvent event .. => site.add caller .publishes (.definition .event event)
  | .sendSignal contract address payload _ => site.add caller (.sends address payload) (.signal contract)
  | .awaitMatch clauses _ => do
    for clause in clauses do
      match clause.source with
      | .timer _ => pure ()
      | .signal binding fields _ =>
        (site.atStep (.clause clause.id)).add (.signal binding.schema) (.receivesMessage binding.name fields none clause.next) caller
      | .inbound binding fields _ ticket responses =>
        (site.atStep (.clause clause.id)).add (.request binding.schema) (.receivesMessage binding.name fields (some (ticket,responses)) clause.next) caller
      | .interaction ref _ obligation _ =>
        (site.atStep (.clause clause.id)).add (.incoming ref) (.awaits obligation clause.next) caller
  | .reply contract obligation .. => site.add caller (.replies obligation) (.reply contract)
  | .compensationScope _ groups .. => do
    for g in groups do
      child caller site ⟨g.process, g.contract, g.accepted, "refused", .propagate⟩ .work
  | .forkProjected branches _ _ done _ => do
    for b in branches do
      child caller site ⟨b.process, b.contract, done.caseId, "failed", .propagate⟩ .work
  | .forkOwned process contract _ _ _ done _ => do
    child caller site ⟨process, contract, done.caseId, "failed", .propagate⟩ .work
  | .invokeOwned process contract mapping cancellation _ _ routes => do
    child caller site ⟨process, contract, mapping.completed, mapping.failed, cancellation⟩ .work
    site.add caller .requests (.request contract)
    for route in routes do site.add (.request contract) (.outcome route) caller
  | .invokeProcess c _ purpose _ => child caller site c purpose
  | .forEachPartition work .. => child caller (site.atStep .body) work.child .work
  | .cancellationFinalizer c => (site.atStep .finalizer).add caller (.cleanup c) (.definition .workflow c.process)
  | .completeRecord .. | .fork .. | .join .. | .timer .. | .durableCut .. | .repeatAcrossActivation .. => pure ()

-- Visit each labeled continuation separately, never by following a transfer.
-- Cycles and repeated activations therefore cannot duplicate a static site.
private def flow (caller : Node) (site : Site) : Process.Flow result → Build Unit
  | .saga _ body _ undo next => do
    flow caller (site.atStep .body) body
    flow caller (site.atStep .undo) undo
    flow caller (site.atStep .next) next
  | .atomic _ body next | .forEach _ _ body next => do
    flow caller (site.atStep .body) body
    flow caller (site.atStep .next) next
  | .rollback _ handler => flow caller (site.atStep .rollback) handler
  | .fetch _ query _ next => do
    site.add caller .reads (.definition .query query)
    flow caller (site.atStep .next) next
  | .nonempty _ _ next => flow caller (site.atStep .next) next
  | .one _ empty many next => do
    flow caller (site.atStep .empty) empty
    flow caller (site.atStep .many) many
    flow caller (site.atStep .next) next
  | .invokeProcess target .. => site.add caller .calls (.definition .workflow target)
  | .advance | .done _ | .fail _ => pure ()
  | .sendExchange port _ next reply => do
    site.add caller (.stages port) (.signal port.target)
    if let some (response, _) := reply then
      site.add (.signal response.target) (.awaitsTurn port.target response next) caller
  | .performInto action .. => task caller site action
  | .perform action yes no => do
    task caller site action
    flow caller (site.atStep .yes) yes
    flow caller (site.atStep .no) no
  | .boundChoice _ yes no | .choice _ yes no | .matchText _ _ yes no => do
    flow caller (site.atStep .yes) yes
    flow caller (site.atStep .no) no
  | .fork branches _ _ yes no => do
    for branch in branches do
      for action in branch.tasks, i in [:branch.tasks.length] do
        task caller (site.atStep (.branch branch.id i)) action
    flow caller (site.atStep .yes) yes
    flow caller (site.atStep .no) no
  | .effect instruction => effect caller (site.atStep .adapter) instruction

private def workflow (doc : Process.Document) : Build Unit := do
  let caller := Node.definition .workflow doc.target
  let site : Site := { source := some doc.source }
  flow caller site doc.definition.entry
  for (label, body) in doc.definition.continuations do
    flow caller (site.atStep (.continuation label)) body
  if let some c := doc.definition.finalizer then
    (site.atStep .finalizer).add caller (.cleanup c) (.definition .workflow c.process)


-- The catalog may include entities that this query never visits. Follow
-- actual scans, preserving self-joins and nested observations as distinct sites.
private def scans (query : Node) (site : Site) : Query.Node params result → Build Unit
  | .scan target => site.add query .reads (.definition .entity target)
  | .sumOver _ input .. | .page input _ | .filter input _ | .project input _ | .group input .. =>
    scans query (site.atStep .input) input
  | .join left right .. | .leftJoin _ left right .. => do
    scans query (site.atStep .left) left
    scans query (site.atStep .right) right
  | .bind name outer inner .. => do
    scans query (site.atStep .outer) outer
    scans query (site.atStep (.subquery name)) inner

private def operations (app : IR.Application.Definition) : Build Unit := do
  for group in app.entities do
    let owner := entity group.state.root.subject
    for init in group.state.creates do
      Site.add {} owner .owns (.definition .initializer init.target)
    for read in group.state.queries do
      Site.add {} owner .owns (.definition .read read.target)
    for op in group.transitions do
      let doc := op.document
      let site : Site := { source := some doc.source }
      site.add owner .owns (.definition .transition doc.target)
      emissions doc.target site doc.definition.body
  for query in app.queries do
    scans (.definition .query query.target) { source := some query.source } query.definition.plan
  for doc in app.workflows do workflow doc

-- A projection is shared across subscriptions. Several endpoints can expose
-- the same subscription without creating several logical deliveries.
private def consumers (app : IR.Application.Definition) (streams : List Storage.StreamView)
    (views : List IR.Materialization) (sources : List Storage.Stream) : Except String (Array Edge) := do
  let mut edges := #[]
  let mut seen : Std.TreeMap String Storage.StreamView := {}
  let mut projections : Std.TreeMap String Storage.Stream := {}
  -- Keep the first-use order of existing subscriptions. A direct change
  -- flow can introduce a projection even without a materialized subscriber.
  let retained := streams.map fun v => (v.stream, some v)
  let direct := sources.filterMap fun s => match s with
    | .published .. | .changes _ => none
    | .updates _ => some (s, none)
  for (stream, subscription) in retained ++ direct do
    let id := stream.target.id
    if let some prior := projections[id]? then
      unless prior == stream do throw s!"conflicting stream '{id}'"
    else
      projections := projections.insert id stream
      if let .updates update := stream then
        edges := edges.push ⟨.definition .entity update.subject, .changes update.target, .projects, none, []⟩
    let some view := subscription | continue
    app.checkSubscription view
    if let some prior := seen[view.target.id]? then
      unless prior == view do throw s!"conflicting subscription '{view.target.id}'"
    else
      seen := seen.insert view.target.id view
      edges := edges.push ⟨.stream stream, .subscription view.target,
        .subscribes stream.publisher? view.maintenance, none, []⟩
  let mut maintained : Std.TreeMap String IR.Materialization := {}
  for view in views do
    let ref := view.projection.target
    if let some prior := maintained[ref.id]? then
      unless prior == view do throw s!"conflicting materialization '{ref.id}'"
    else
      maintained := maintained.insert ref.id view
      edges := edges.push ⟨entity view.projection.owner.subject, .materialization ref,
        .maintains view.maintenance, none, []⟩
  return edges

-- Collect interfaces independently of site multiplicity. Operation signatures
-- come from linked definitions, including unused private declarations.
private abbrev Interfaces := StateM (Array Computation)

private def update (n : Node) (f : Computation → Computation) : Interfaces Unit :=
  modify fun cs => match cs.findIdx? (·.node == n) with
    | some i => cs.modify i f
    | none => cs.push (f { node := n })

private def input (n : Node) (p : Port .input) : Interfaces Unit :=
  update n fun c => if c.inputs.contains p then c else { c with inputs := c.inputs.push p }

private def output (n : Node) (p : Port .output) : Interfaces Unit :=
  update n fun c => if c.outputs.contains p then c else { c with outputs := c.outputs.push p }

private def declarations (app : IR.Application.Definition) : Interfaces Unit := do
  for group in app.entities do
    let root := group.state.root
    let subject := entity root.subject
    output subject (.snapshot subject root.schema)
    for init in group.state.creates do
      let n := Node.definition .initializer init.target
      modify (·.push (.operation n text (.object root.schema.shape) [] root.schema.fields))
    for read in group.state.queries do
      let n := Node.definition .read read.target
      modify (·.push (.operation n text (.optional read.result)))
      input n (.snapshot subject root.schema)
    for op in group.transitions do
      let n := Node.definition .transition op.document.target
      let d := op.document.definition
      let result := match d.outputs with
        | .text => text
        | .closed _ e => enumeration e
      modify (·.push (.operation n (.object d.input.shape) result d.input.fields))
      input n (.snapshot subject root.schema)
  for doc in app.workflows do
    let d := doc.definition
    modify (·.push (.operation (.definition .workflow doc.target)
      (.object d.input.shape) (enumeration d.result) d.input.fields))
  for doc in app.queries do
    let d := doc.definition
    modify (·.push (.operation (.definition .query doc.target) (.object d.params) (.collection d.result)))

-- Only a linked body establishes the type of a call. An adapter instruction
-- may name the same target without supplying its argument or result mapping.
private def callPorts (caller target : Node) (linked : Bool) : Interfaces Unit := do
  let cs ← get
  let callee := if linked then cs.find? (·.node == target) else none
  let arg := callee.bind fun c => c.inputs.find? (·.boundary == .argument target)
  let result := callee.bind fun c => c.outputs.find? (·.boundary == .result target)
  output caller { boundary := .argument target, payload := arg.bind (·.payload)
                  constraints := (arg.map (·.constraints)).getD [] }
  input caller { boundary := .result target, payload := result.bind (·.payload)
                 constraints := (result.map (·.constraints)).getD [] }

private def published (app : IR.Application.Definition) (origin stream : Node) : Option Contract := do
  let .definition .transition producer := origin | none
  for group in app.entities do
    for op in group.transitions do
      if op.document.target == producer then
        match op.document.definition.outputs with
        | .text => return text
        | .closed (.plain k) _ => return k
        | .closed (.named events) _ =>
          let event ← events.find? (fun e => Node.event e == stream)
          return .object event.fields
  none

-- Change projections can observe an external table declared only in a
-- query catalog. A bare external reference supplies no row layout.
private def observation (app : IR.Application.Definition) (n : Node) : Option SchemaDefinition := do
  for group in app.entities do
    if entity group.state.root.subject == n then return group.state.root.schema
    if let some link := group.state.references.find? (fun r => entity r.target.subject == n) then
      return link.target.schema
  for doc in app.queries do
    if let some src := doc.definition.sources.find? (fun s => entity s.subject == n) then
      return src.schema
  none

-- Both materialized subscribers and flow destinations consume the same
-- boundary. Only changes introduce a producer here. Event outputs must be
-- established by actual publication sites in the transition body.
private def occurrencePorts (a b : Node) (stream : Storage.Stream) : Interfaces Unit := do
  let payload := some (Contract.object stream.fields)
  if let .updates _ := stream then
    output a { boundary := .occurrence a, payload, producer := some a }
  input b { boundary := .occurrence a, payload,
            producer := stream.publisher?.map (.definition .transition ·) }

-- Invert the bounded record subset checked by the workflow linker.
private def messageShape : Nat → Wire.Layout → Option Shape
  | 0, _ => none
  | depth + 1, fields => do
    let mut row := Shape.nil
    for (name, kind) in fields.reverse do
      let field : Contract ← match kind with
        | .flag => pure flag
        | .integer => pure integer
        | .text => pure text
        | .object child => do pure (.object (← messageShape depth child))
        | .collection child => do pure (.collection (← messageShape depth child))
        | _ => none
      row := .field name field row
    return row

-- Resolve only the named producer in the same workflow. Never infer a
-- sender's type from the expected type at its destination.
private def messageOutput (edges : Array Edge) (sender target : Node) (use : Use) : Option Contract := do
  let layouts : List Wire.Layout := edges.toList.filterMap fun edge => do
    guard (edge.destination == sender)
    let .receivesMessage name fields request _ := edge.use | none
    match use with
    | .sends _ payload =>
      guard (payload.binding == name && payload.fields.isEmpty)
      some fields
    | .replies ticket =>
      let (id, responses) ← request
      guard (id == ticket)
      (responses.find? (fun c => Node.reply c.contract == target)).map (·.payload)
    | _ => none
  let [fields] := layouts.eraseDups | none
  return .object (← messageShape Process.replyDepth fields)

private def interfaces (app : IR.Application.Definition) (edges : Array Edge)
    (streams : List Storage.StreamView) (views : List IR.Materialization)
    (request : Option RequestContract) : Interfaces Unit := do
  declarations app
  for e in edges do
    let a := e.origin
    let b := e.destination
    match e.use with
    | .owns | .evaluates => pure ()
    | .reads =>
      if let .definition .query _ := a then
        -- The dependency follows the scan. Observations flow back to the query.
        if let some schema := observation app b then
          output b (.snapshot b schema)
          input a (.snapshot b schema)
      else callPorts a b (!e.path.contains .adapter)
    | .calls => callPorts a b (!e.path.contains .adapter)
    | .child c _ | .cleanup c =>
      let protocol := Node.request c.contract
      output a { boundary := .argument protocol, payload := none }
      for id in [c.returned, c.failed] do
        input a { boundary := .outcome protocol id, payload := none }
    | .receives stream => occurrencePorts a b stream
    | .publishes =>
      output a { boundary := .occurrence b, payload := published app a b, producer := some a }
    | .exchange fields =>
      output a { boundary := .message b, payload := (messageShape Process.replyDepth fields).map .object }
    | .requests => output a { boundary := .argument b, payload := none }
    | .outcome route =>
      if let .reply _ := a then
        input b { boundary := .message a, payload := (route.reply?.bind (messageShape Process.replyDepth)).map .object }
      else input b { boundary := .outcome a route.caseId, payload := none }
    | .stages port =>
      output a { boundary := .message b, payload := (messageShape Process.replyDepth port.fields).map .object }
    | .sends .. | .replies .. => output a { boundary := .message b, payload := messageOutput edges a b e.use }
    | .awaitsTurn _ port _ =>
      input b { boundary := .message a, payload := (messageShape Process.replyDepth port.fields).map .object }
    | .receivesMessage _ fields .. =>
      input b { boundary := .message a, payload := (messageShape Process.replyDepth fields).map .object }
    | .awaits .. => input b { boundary := .message a, payload := none }
    | .dispatch _ => output a { boundary := .argument b, payload := request.map (.object ·.input) }
    | .success => input b { boundary := .success a, payload := request.map (.object ·.output) }
    | .failure => input b { boundary := .failure a, payload := request.map (.object ·.errors) }
    | .projects =>
      let schema := observation app a
      for side in [Storage.ChangeImage.before, .after] do
        output a (.image a side schema)
        input b (.image a side schema)
    | .subscribes .. =>
      if let some view := streams.find? (fun v => Node.subscription v.target == b) then
        occurrencePorts a b view.stream
    | .maintains _ =>
      if let some v := views.find? (fun v => Node.materialization v.projection.target == b) then
        let schema := v.projection.owner.schema
        output a (.snapshot a schema)
        input b (.snapshot a schema)
        output b { boundary := .result b, payload := some (.object v.projection.result) }

private def finish (app : IR.Application.Definition) (build : Build Unit)
    (streams : List Storage.StreamView := []) (views : List IR.Materialization := [])
    (request : Option RequestContract := none)
    (operators : List Computation := []) : InteractionGraph :=
  let edges := (build.run #[]).2
  let cs := ((interfaces app edges streams views request).run operators.eraseDups.toArray).2
  let vertices := cs.toList.map (·.node) ++ edges.toList.flatMap fun e => [e.origin, e.destination]
  ⟨app.target, vertices.eraseDups.toArray, edges, cs⟩

/-- Static sites contributed by a relational flow. The flow retains
its own mapping, while the graph tracks the two protocol boundaries. -/
structure FlowSite where
  /-- Exact identity of the owning flow. -/
  flow : Ref
  /-- Publication or change projection supplying the relational input. -/
  stream : Storage.Stream
  /-- Structural ports derived from the executable definition. -/
  operator : Computation
  /-- Operation invoked after projection. -/
  operation : Node
  /-- Location of the mapping declaration. -/
  source : String

/-- Interpret the already linked catalog. Deployment inspection supplies
additional semantic consumers, including subscriptions with no public GET. -/
def derive (app : IR.Application.Definition) (streams : List Storage.StreamView := [])
    (views : List IR.Materialization := []) (flows : List FlowSite := []) :
    Except String InteractionGraph := do
  let mut feeds := []
  let mut stored := []
  let mut queries := app.queries
  for endpoint in app.endpoints do
    match endpoint with
    | .grouped _ query => queries := queries.push query
    | .correction .. => pure ()
    | .streamGet _ _ view => feeds := view :: feeds
    | .materialized _ _ view => stored := view :: stored
    | .http .. | .view .. | .transaction .. | .admission .. | .jsonLines .. => pure ()
  -- Deployment-owned queries also contribute typed ports and scan edges.
  let app := { app with queries }
  let streams := feeds.reverse ++ streams
  let views := stored.reverse ++ views
  for r in flows do app.checkStream r.stream
  let subscriptions ← consumers app streams views (flows.map (·.stream))
  return finish app (streams := streams) (views := views) (operators := flows.map (·.operator)) do
    operations app
    modify (· ++ subscriptions)
    for r in flows do
      let site : Site := { source := some r.source }
      site.add (.stream r.stream) (.receives r.stream) (.transform r.flow)
      site.add (.transform r.flow) .evaluates r.operator.node
      site.add (.transform r.flow) .calls r.operation

end InteractionGraph

/-- Inspect all linked operations, even private ones. Routes and resources
are intentionally absent. This performs static linking without a solver. -/
def Application.interactions (app : Application) : Except String InteractionGraph := do
  InteractionGraph.derive (← app.lower)

open InteractionGraph in
/-- The bounded request profile wraps an application. Preserve the outbound
request and both statically routed replies, including the commit boundary. -/
def Interaction.interactions {root : Entity s} {cmd : Schema} {result : EnumSchema}
    {publishes : Events} {contract : RequestContract}
    (plan : Interaction root cmd result publishes contract) (partition : String)
    (invariant : Expr s.shape .nil flag) (seed : Record s.shape)
    (partitionValid : Get.validPartition partition = true := by decide) :
    Except String InteractionGraph := do
  let spec ← plan.lower partition invariant seed partitionValid
  let request := Node.request spec.contract.target
  let site : Site := { source := some plan.start.source }
  return finish spec.program (request := some contract) do
    operations spec.program
    site.add (Node.transition plan.start) (.dispatch spec.settlement) request
    site.add request .success (Node.transition plan.success.handler)
    site.add request .failure (Node.transition plan.failure.handler)

end Cohesive.Portable
