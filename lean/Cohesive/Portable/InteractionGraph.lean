import Cohesive.Portable.Interaction
import Cohesive.Portable.Definitions

/-!
# Static interactions

A read-only interpretation of the linked definitions. An edge means that a site
exists, even on a conditional or compensation path. It says nothing about how
often it runs, whether the host supports it, or which provider implements it.
-/
namespace Cohesive.Portable
open IR

namespace InteractionGraph

/-- Keep the catalog namespace even where two roles share an exact reference.
An await clause may name an incoming contract without specifying its family.
Anonymous outputs are private to a producer and cannot satisfy a named subscription. -/
inductive Node where
  /-- A local catalog symbol or a required operation in the indicated namespace. -/
  | definition (kind : DefinitionKind) (target : Ref)
  /-- Externally keyed entity with no declared revision. -/
  | external (name : String)
  /-- Request protocol shared by the caller and its outcome routes. -/
  | request (contract : Ref)
  /-- Explicit reply contract used to discharge a process obligation. -/
  | reply (contract : Ref)
  /-- Directed notification with no response obligation. -/
  | signal (contract : Ref)
  /-- Interaction awaited by contract, with no inferred producer or family. -/
  | incoming (contract : Ref)
  /-- Unaddressable text or record emission scoped to its transition. -/
  | anonymous (producer : Ref)
  /-- A projection over committed before and after images. -/
  | changes (projection : Ref)
  /-- One independently maintained occurrence collection. -/
  | subscription (consumer : Ref)
  /-- Stored point projection, distinct from its query. -/
  | materialization (query : Ref)
  deriving BEq, Lean.ToJson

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
  /-- Return direction to a specific caller and outcome continuation. -/
  | outcome (route : Process.Outcome)
  /-- Signal with a runtime address expression. -/
  | sends (address : Process.ValuePath)
  /-- An incoming contract that may resume the waiting process. -/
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
  deriving BEq, Lean.ToJson

namespace InteractionGraph

/-- Look up the exact workflow selected by a typed declaration. -/
def Node.workflow (w : Workflow input result) : Node :=
  .definition .workflow ⟨w.id, w.revision⟩

/-- Look up a transition without repeating its identity or revision. -/
def Node.transition (op : Command root input events output) : Node :=
  .definition .transition ⟨op.id, op.revision⟩

/-- Look up a named publication by its contract, independently of the producer. -/
def Node.event (event : EventContract) : Node :=
  .definition .event ⟨event.id, event.revision⟩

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
  | .request contract _ _ _ outcomes => do
    site.add caller .requests (.request contract)
    for outcome in outcomes do
      site.add (.request contract) (.outcome outcome) caller
  | .emitEvent event .. => site.add caller .publishes (.definition .event event)
  | .sendSignal contract address .. => site.add caller (.sends address) (.signal contract)
  | .awaitMatch clauses _ => do
    for clause in clauses do
      match clause.source with
      | .timer _ => pure ()
      | .interaction ref _ obligation _ =>
        (site.atStep (.clause clause.id)).add (.incoming ref) (.awaits obligation clause.next) caller
  | .reply contract obligation .. => site.add caller (.replies obligation) (.reply contract)
  | .invokeProcess c _ purpose _ => child caller site c purpose
  | .forEachPartition work .. => child caller (site.atStep .body) work.child .work
  | .cancellationFinalizer c => (site.atStep .finalizer).add caller (.cleanup c) (.definition .workflow c.process)
  | .fork .. | .join .. | .timer .. | .durableCut .. | .repeatAcrossActivation .. => pure ()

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
  | .perform action yes no => do
    task caller site action
    flow caller (site.atStep .yes) yes
    flow caller (site.atStep .no) no
  | .choice _ yes no | .matchText _ _ yes no => do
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
  | .page input _ | .filter input _ | .project input _ | .group input .. =>
    scans query (site.atStep .input) input
  | .leftJoin _ left right .. => do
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
    (views : List IR.Materialization) : Except String (Array Edge) := do
  let mut edges := #[]
  let mut seen : Std.TreeMap String Storage.StreamView := {}
  let mut projections : Std.TreeMap String Storage.Stream := {}
  for view in streams do
    app.checkSubscription view
    let stream := view.stream
    let id := stream.target.id
    if let some prior := projections[id]? then
      unless prior == stream do throw s!"conflicting stream '{id}'"
    else
      projections := projections.insert id stream
      if let .updates update := stream then
        edges := edges.push ⟨.definition .entity update.subject, .changes update.target, .projects, none, []⟩
    if let some prior := seen[view.target.id]? then
      unless prior == view do throw s!"conflicting subscription '{view.target.id}'"
    else
      seen := seen.insert view.target.id view
      let (origin, filter) := match stream with
        | .updates update => (Node.changes update.target, none)
        | .published _ producer => (Node.definition .event stream.target, producer)
      edges := edges.push ⟨origin, .subscription view.target, .subscribes filter view.maintenance, none, []⟩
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

private def finish (app : IR.Application.Definition) (build : Build Unit) : InteractionGraph :=
  let edges := (build.run #[]).2
  let roots := app.workflows.toList.map (fun w => Node.definition .workflow w.target) ++
    app.queries.toList.map (fun q => Node.definition .query q.target)
  let vertices := roots ++ edges.toList.flatMap fun e => [e.origin, e.destination]
  ⟨app.target, vertices.eraseDups.toArray, edges⟩

/-- Interpret the already linked catalog. Deployment inspection supplies
additional semantic consumers, including subscriptions with no public GET. -/
def derive (app : IR.Application.Definition) (streams : List Storage.StreamView := [])
    (views : List IR.Materialization := []) : Except String InteractionGraph := do
  let mut feeds := []
  let mut stored := []
  for endpoint in app.endpoints do
    match endpoint with
    | .streamGet _ _ view => feeds := view :: feeds
    | .materialized _ _ view => stored := view :: stored
    | .http .. | .view .. | .transaction .. | .admission .. | .jsonLines .. => pure ()
  let subscriptions ← consumers app (feeds.reverse ++ streams) (stored.reverse ++ views)
  return finish app (operations app *> modify (· ++ subscriptions))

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
  return finish spec.program do
    operations spec.program
    site.add (Node.transition plan.start) (.dispatch spec.settlement) request
    site.add request .success (Node.transition plan.success.handler)
    site.add request .failure (Node.transition plan.failure.handler)

end Cohesive.Portable
