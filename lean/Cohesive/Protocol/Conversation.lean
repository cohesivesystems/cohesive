import Cohesive.Protocol.Composition

/-!
# Multiparty protocols

The choreography owns the legal histories. Each message advances one
registration. The linked program has typed participant ports and explicit
timed choices. Transport and custody are checked separately. There is no
implicit send, provider clock or inferred business guarantee.
-/
namespace Cohesive.Protocol
open Portable Portable.InteractionGraph

/-- A directed message contract. Its identity also names the logical flow.
The roles are scoped to this protocol, independently of deployment. -/
structure Exchange where
  /-- Exact name and revision of this direction. -/
  target : IR.Ref
  /-- Role allowed to originate the message. -/
  sender : IR.Ref
  /-- Role to which the message is addressed. -/
  receiver : IR.Ref
  /-- Ordered payload layout. -/
  fields : Shape
  /-- Delivery obligations independent of the conversation journal. -/
  requires : Flow.Requirements
  /-- Declaration site used in flow diagnostics. -/
  location : String

/-- Successors are authored choices. No received value is a continuation. -/
inductive Next where
  /-- Open a new occurrence, even on a return to the same phase. -/
  | enter (phase : String)
  /-- Close this instance with a domain outcome. -/
  | finish (outcome : String)
  deriving BEq, Lean.ToJson

/-- One active choice. A finite deadline is relative to entry in milliseconds.
An absent deadline permits an indefinitely outstanding decision. -/
structure Phase (message : Type) where
  /-- Local identity within one protocol revision. -/
  name : String
  /-- Mutually exclusive arrivals and their continuations. -/
  choices : List (message × Next)
  /-- Duration and timeout continuation, independent of transport retries. -/
  timeout : Option (Nat × Next) := none
  /-- Source protocol of an inlined phase, when assembling a larger transaction. -/
  origin : Option IR.Ref := none
  /-- Require the prior receiver to forward the exact received record. -/
  forwardFrom : Option IR.Ref := none
  deriving Lean.ToJson

/-- A finite control graph. Cycles require a fresh observation per step. -/
structure Conversation where
  /-- Stable protocol revision. -/
  target : IR.Ref
  /-- Initial wait. -/
  initial : String
  /-- The participating roles and their ports are inferred from these exchanges. -/
  phases : List (Phase Exchange)

namespace Conversation

/-- Checked portable choreography, before physical placement. -/
structure Program where
  private mk ::
  /-- Exact protocol identity. -/
  target : IR.Ref
  /-- First phase of every instance. -/
  initial : String
  /-- Participant interfaces derived from the directions. -/
  roles : Array Computation
  /-- Each nominal message linked once against its source and destination. -/
  flows : Array Flow
  /-- Ordered by phase name with exact message references. -/
  phases : List (Phase IR.Ref)
  deriving Lean.ToJson

/-- Failures at the owning layer retain the offending phase, role or flow. -/
inductive Problem where
  /-- Malformed or conflicting participant or protocol identity. -/
  | identity (target : IR.Ref)
  /-- Missing, duplicate or empty state, invalid successor or timer. -/
  | invalidPhase (name : String)
  /-- A phase must be reachable and have some path to an outcome. -/
  | stranded (name : String)
  /-- The first protocol does not expose this outcome. -/
  | missingOutcome (name : String)
  /-- A forwarding edge needs the same layout, the previous recipient as
  sender and the specified predecessor on every entry path. -/
  | invalidForward (name : String)
  /-- Invalid or ambiguous exchange declaration. -/
  | invalidMessage (target : IR.Ref)
  /-- Original typed port or requirement failure. -/
  | link (diagnostic : Flow.Diagnostic)
  /-- Bind each direction once and only once. -/
  | coverage (target : IR.Ref)
  /-- Missing durable state authority or evidence. -/
  | custody
  /-- Preserve the channel compiler's original rejection and pins. -/
  | channel (reason : Protocol.Error)
  deriving BEq, Lean.ToJson

private def named (s : String) := Flow.validRef ⟨s, 1⟩

private def successors (p : Phase α) := p.choices.map Prod.snd ++ p.timeout.toList.map Prod.snd

-- Finite graph closure in both directions. A path to some outcome is
-- structural evidence only. A participant can still fail to respond.
private def checkGraph (initial : String) (phases : List (Phase IR.Ref)) : Except Problem Unit := do
  let names := phases.map (·.name)
  unless names.contains initial do throw (.invalidPhase initial)
  for p in phases do
    unless named p.name && names.count p.name == 1 && !p.choices.isEmpty &&
        p.timeout.all (fun (ms, _) => ms > 0 && ms < 2^63) do throw (.invalidPhase p.name)
    for next in successors p do
      match next with
      | .enter name => unless names.contains name do throw (.invalidPhase name)
      | .finish outcome => unless named outcome do throw (.invalidPhase p.name)
  let mut reached := [initial]
  let mut exits : List String := []
  for _ in phases do
    for p in phases do
      for next in successors p do
        if let .enter dest := next then
          if reached.contains p.name then reached := reached.insert dest
        if (match next with | .finish _ => true | .enter dest => exits.contains dest) then
          exits := exits.insert p.name
  for name in names do
    unless reached.contains name && exits.contains name do throw (.stranded name)

-- Identity forwarding is a local handoff. Check all incoming paths,
-- including loops, before allowing the receiver to rely on the last input.
private def checkForward (initial : String) (phases : List (Phase IR.Ref)) (flows : Array Flow) :
    Except Problem Unit := do
  for phase in phases do
    let some ref := phase.forwardFrom | continue
    let error := Problem.invalidForward phase.name
    if initial == phase.name then throw error
    let some prior := flows.find? (·.declaration.target == ref) | throw error
    for fromPhase in phases do
      if fromPhase.timeout.any (·.2 == .enter phase.name) ||
          fromPhase.choices.any (fun (msg, next) => next == .enter phase.name && msg != ref) then
        throw error
    for (msg, _) in phase.choices do
      let some next := flows.find? (·.declaration.target == msg) | throw error
      unless next.declaration.origin == prior.declaration.destination &&
          next.source.payload == prior.sink.payload do throw error

private def boundary (e : Exchange) : Boundary := .message (.incoming e.target)

private def participant (messages : List Exchange) (role : IR.Ref) : Computation := {
  node := .operator role
  inputs := (messages.filter (·.receiver == role)).toArray.map fun e =>
    { boundary := boundary e, payload := some (.object e.fields), producer := some (.operator e.sender) }
  outputs := (messages.filter (·.sender == role)).toArray.map fun e =>
    { boundary := boundary e, payload := some (.object e.fields), producer := some (.operator e.sender) }
}

private def direction (e : Exchange) : Flow.Declaration :=
  { target := e.target, origin := .operator e.sender, destination := .operator e.receiver,
    connection := .direct (some (boundary e)), requires := e.requires, location := e.location }

/-- Lower once to a provider-independent graph. Declaration order cannot
break a tie between branches. Conflicting role revisions are rejected. -/
def compile (c : Conversation) : Except Problem Program := do
  unless Flow.validRef c.target do throw (.identity c.target)
  let mut roles : List IR.Ref := []
  let mut messages : List Exchange := []
  let mut phases := []
  for phase in c.phases.mergeSort (fun a b => a.name <= b.name) do
    if let some origin := phase.origin then
      unless Flow.validRef origin do throw (.identity origin)
    let mut choices : List (IR.Ref × Next) := []
    for (e, next) in phase.choices.mergeSort (fun a b => a.1.target.id <= b.1.target.id) do
      for role in [e.sender, e.receiver] do
        if !Flow.validRef role || roles.any (fun r => r.id == role.id && r != role) then
          throw (.identity role)
        roles := roles.insert role
      if e.sender == e.receiver || !named e.location || !e.fields.names.all named ||
          e.fields.names.eraseDups != e.fields.names || (checkWorkflowInput e.fields).toOption.isNone ||
          choices.any (·.1.id == e.target.id) then throw (.invalidMessage e.target)
      if let some prior := messages.find? (·.target.id == e.target.id) then
        unless direction prior == direction e && prior.fields == e.fields do throw (.invalidMessage e.target)
      else messages := e :: messages
      choices := (e.target, next) :: choices
    phases := (⟨phase.name, choices.reverse, phase.timeout, phase.origin, phase.forwardFrom⟩ : Phase IR.Ref) :: phases
  phases := phases.reverse
  checkGraph c.initial phases
  messages := messages.mergeSort (fun a b => a.target.id <= b.target.id)
  let peers := (roles.mergeSort (fun a b => a.id <= b.id)).toArray.map (participant messages)
  let flows ← (Flow.link c.target peers (messages.map direction)).mapError Problem.link
  checkForward c.initial phases flows
  return ⟨c.target, c.initial, peers, flows, phases⟩

/-- Continue one named outcome with another protocol. Other outcomes
remain visible. Inlining shares roles by exact identity and one journal.
Give the composite a fresh identity. Ambiguous phase names and conflicting
message definitions fail ordinary compilation. With an explicit forward
the next exchange must repeat the exact triggering payload. -/
def followedBy (first : Conversation) (outcome : String) (second : Conversation)
    (target : IR.Ref) (forward : Option Exchange := none) : Except Problem Conversation := do
  let _ ← first.compile
  let _ ← second.compile
  if target.id == first.target.id || target.id == second.target.id then throw (.identity target)
  unless first.phases.any (fun p => (successors p).contains (.finish outcome)) do
    throw (.missingOutcome outcome)
  let redirect := fun next =>
    if next == .finish outcome then Next.enter second.initial else next
  let left := first.phases.map fun p => { p with
    origin := some (p.origin.getD first.target)
    choices := p.choices.map fun (e, next) => (e, redirect next)
    timeout := p.timeout.map fun (ms, next) => (ms, redirect next) }
  let right := second.phases.map fun p => { p with
    origin := some (p.origin.getD second.target)
    forwardFrom := if p.name == second.initial then forward.map (·.target) else p.forwardFrom }
  let combined := { first with target, phases := left ++ right }
  let _ ← combined.compile
  return combined

/-- Independent assumption about the conversation journal. The authority
retains the active wait and all accepted observations through recovery and
the retry horizon. This includes waits without a finite deadline. -/
structure Journal where
  /-- Versioned state owner. -/
  authority : IR.Ref
  /-- Evidence for atomic admission, retention and recovery. -/
  evidence : IR.Ref
  deriving Lean.ToJson

/-- A checked assignment of every direction and the conversation state.
It does not advertise a new channel guarantee. -/
structure Realization where
  private mk ::
  /-- Logical program, independent of the selected facilities. -/
  program : Program
  /-- Explicit persistence premise. -/
  journal : Journal
  /-- Exact carrier for each message in program order. -/
  routes : List (IR.Ref × Route)
  /-- Deduplicated transitive configuration and evidence. -/
  dependencies : List Dependency
  deriving Lean.ToJson

/-- Bind native or previously constructed channels. Each direction is
independently routable, even when several use one physical service. -/
def Program.realize (p : Program) (journal : Journal) (catalog : List Supply)
    (routes : List (IR.Ref × Route)) : Except Problem Realization := do
  unless Flow.validRef journal.authority && Flow.validRef journal.evidence do throw .custody
  for (target, _) in routes do
    unless p.flows.any (·.declaration.target == target) do throw (.coverage target)
  let paths ← p.flows.toList.mapM fun flow => do
    let id := flow.declaration.target
    let [(_, route)] := routes.filter (·.1 == id) | throw (.coverage id)
    pure (route, flow)
  let pins ← (dependenciesFor p.target catalog (paths.map fun pair => [pair])).mapError Problem.channel
  return ⟨p, journal, paths.map fun (r, f) => (f.declaration.target, r), pins⟩

end Conversation
end Cohesive.Protocol
