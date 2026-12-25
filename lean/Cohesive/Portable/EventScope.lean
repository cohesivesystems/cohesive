import Cohesive.Portable.WorkflowIR

/-! Reference scheduling for a linked, finite event scope. A registration is
the exact attempt, branch and acyclic wait label in the pinned document.
The caller supplies absolute time, evaluated deadlines and admitted messages.
No wall clock or transport participates in replay. -/
namespace Cohesive.Portable.IR.Process.EventScope

/-- Private, acyclic branch labels shared by admission and reference scheduling. -/
def members (label : String) (branches : List ScheduledBranch)
    (handlers : List (String × HandlerMode)) (blocks : List (String × Flow r)) :
    Except String (List String) := do
  let mut owned := []
  for branch in branches do
    let mut visited := []
    let handler := handlers.lookup branch.id
    if handler.isSome then
      unless blocks.lookup branch.entry.target matches some (.effect (.awaitMatch ..)) do
        throw "a subscription must start with awaitMatch"
    -- Check every exit, including timer fallbacks. Only finite, acyclic
    -- handlers have a unique registration per (scope, branch, label).
    let mut frontier := [branch.entry.target]
    for _ in [:blocks.length] do
      let mut successors := []
      for cursor in frontier do
        if cursor == label then continue
        if owned.contains cursor then throw "scope branches share a continuation"
        if !visited.contains cursor then visited := cursor :: visited
        let some (.effect op) := blocks.lookup cursor | throw "expected scoped operation"
        match op with
        | .awaitMatch clauses _ =>
          if handler == some .interrupting && cursor != branch.entry.target then throw "interrupt cannot rearm"
          if clauses.any (fun c => match c.source with
            | .timer due => due.computed?.isSome
            | .signal input _ guard => guard.any fun g =>
              g.computed?.isSome || g.fields.length != 1 || (g.binding != "input" && g.binding != input.name)
            | _ => true) then throw "expected a direct signal guard or deadline"
        | .invokeOwned .. =>
          if op.inputs.any (·.binding != "input") then throw "expected immutable child input"
        | .timer .. | .durableCut .. => pure ()
        | _ => throw "unsupported scoped operation"
        let edges ← op.edges
        if !(op matches .invokeOwned ..) && edges.any (·.output.isSome) then throw "unsupported scope binding"
        successors := edges.map (·.target) ++ successors
      frontier := successors.eraseDups
      if frontier.isEmpty then break
    unless frontier.all (· == label) do throw "scope branch must reach its join"
    owned := visited ++ owned
  return owned

/-- An addressed signal after payload validation. No broadcast delivery. -/
structure Delivery where
  /-- Workflow attempt that registered this wait. -/
  attempt : String
  /-- Stable branch identity within the scope. -/
  branch : String
  /-- Continuation label of the exact wait occurrence. -/
  label : String
  /-- Pinned signal contract and revision. -/
  contract : Ref
  /-- Identity reused on retries of this signal. -/
  emission : String
  /-- Validated signal value used by the guard and duplicate check. -/
  payload : Lean.Json := .null
  deriving Lean.ToJson, Lean.FromJson, BEq

/-- The durable outcome of a directed delivery, reused on an exact retry. -/
inductive Receipt where
  /-- The signal selected the continuation of its wait. -/
  | consumed
  /-- Another candidate or an interrupt won the round. -/
  | superseded
  deriving Lean.ToJson, Lean.FromJson, BEq

/-- A validated terminal observation for a propagated invocation. The pinned
invocation label determines the child, contract and exhaustive outcome table. -/
structure ChildExit where
  /-- Parent attempt that owns the invocation. -/
  attempt : String
  /-- Invocation occurrence within the pinned parent document. -/
  label : String
  /-- Case identifier from the child outcome mapping. -/
  outcome : String
  deriving Lean.ToJson, Lean.FromJson, BEq

/-- Sibling cancellation and wait winners survive JSON checkpoint recovery. -/
structure State where
  /-- Workflow identity and revision that define the scope. -/
  target : Ref
  /-- Exact workflow attempt to which deliveries and child observations belong. -/
  attempt : String
  /-- Reciprocal join that declares the branch roles. -/
  join : String
  /-- Absolute deadlines captured from immutable inputs at entry. -/
  deadlines : List (String × Int)
  /-- Input flags available to signal guards. -/
  flags : List (String × Bool) := []
  /-- Branch identities paired with their current continuation labels. -/
  live : List (String × String)
  /-- Selected body or interrupt, retained while accepted work drains. -/
  winner : Option String := none
  /-- Evidence and decision for each admitted emission, including superseded signals. -/
  receipts : List (Delivery × Receipt) := []
  /-- Time of the last recorded advance, used to reject a regressing clock. -/
  observed : Option Int := none
  /-- Child outcomes already used to advance their parent branches. -/
  childExits : List ChildExit := []
  /-- Owned invocation labels awaiting cancellation by the host. A request alone cannot prove closure. -/
  cancellationRequests : List String := []
  /-- Whether parent cancellation closed the active scope. -/
  cancelled : Bool := false
  /-- Winning branch and clause identities in resolution order. -/
  trace : List (String × String) := []
  deriving Lean.ToJson, Lean.FromJson, BEq

/-- Arm an entry or named scope. Capture only its own deadlines and input flags. -/
def start (doc : Document) (attempt : String) (deadline : ValuePath → Except String Int)
    (atLabel : Option String := none) (flags : List (String × Bool) := []) :
    Except String State := do
  let blocks := doc.definition.continuations
  let some entry := (match atLabel with | none => some doc.definition.entry | some name => blocks.lookup name)
    | throw "missing scope entry"
  let .effect (.fork branches _ join) := entry | throw "expected entry fork"
  let some (.effect (.join {mode := .eventScope handlers, ..} _)) := blocks.lookup join
    | throw "expected event scope"
  if attempt.trimAscii.isEmpty then throw "missing attempt"
  -- Capture the immutable input once. A resumed worker never consults a clock
  -- or an expression callback to reconstruct the original absolute deadlines.
  let mut deadlines : List (String × Int) := []
  for name in ← members join branches handlers blocks do
    let some block := blocks.lookup name | throw "missing scope operation"
    let paths : List ValuePath := match block with
      | .effect (.timer path _) => [path]
      | .effect (.awaitMatch clauses _) => clauses.filterMap fun (c : Clause) => match c.source with
        | .timer due => some due.toValuePath
        | _ => none
      | _ => []
    for path in paths do
      let [key] := path.fields | throw "expected direct input deadline"
      if path.binding != "input" then throw "expected immutable deadline"
      if !(deadlines.lookup key).isSome then deadlines := (key, ← deadline path) :: deadlines
  return {target := doc.target, attempt, join, deadlines, flags, live := branches.map fun b => (b.id, b.entry.target)}

/-- Labels of child invocation intents under the pinned document and attempt.
The owner interprets the corresponding invokeOwned arguments and timeout. -/
def children (doc : Document) (s : State) : List String :=
  s.live.filterMap fun (_, label) =>
    if doc.definition.continuations.lookup label matches some (.effect (.invokeOwned ..))
    then some label else none

/-- Parent cancellation closes every token before the next delivery snapshot. -/
def cancel (doc : Document) (s : State) : Except String State := do
  unless doc.target == s.target do throw "wrong scope revision"
  if s.live.isEmpty then return s
  return {s with live := [], cancelled := true,
                 cancellationRequests := children doc s ++ s.cancellationRequests}

/-- Check for a duplicate before testing liveness. A retry can outlive its wait. -/
def receipt (s : State) (msg : Delivery) : Except String (Option Receipt) := do
  if msg.attempt != s.attempt then return none
  if let some (prior, result) := s.receipts.find? (·.1.emission == msg.emission) then
    if prior != msg then throw "conflicting emission"
    return some result
  return none

private def accepts (s : State) (msg : Delivery) (c : Clause) : Except String Bool := do
  let .signal input _ guard := c.source | return false
  if input.schema != msg.contract then return false
  let some g := guard | return true
  let [key] := g.fields | throw "expected direct guard"
  if g.binding == "input" then
    let some enabled := s.flags.lookup key | throw "missing input guard flag"
    return enabled
  (← msg.payload.getObjVal? key).getBool?

/-- Consume at most one operation per live branch in this logical round.
Simultaneous interrupts precede additional handlers and body completion.
Only the original attempt and wait can consume an emission. The transport
owns stale and late reporting. Neither changes the set of receipts. -/
def advance (doc : Document) (s : State) (now : Int)
    (messages : List Delivery := []) (exits : List ChildExit := []) :
    Except String State := do
  unless doc.target == s.target do throw "wrong scope revision"
  let deadline (path : ValuePath) : Except String Int := do
    let [key] := path.fields | throw "expected direct input deadline"
    let some value := s.deadlines.lookup key | throw "missing recorded deadline"
    return value
  let blocks := doc.definition.continuations
  let some (.effect (.join {mode := .eventScope handlers, ..} _)) := blocks.lookup s.join
    | throw "expected event scope"
  if s.observed.any (· > now) then throw "scope time moved backwards"
  let mut receipts := s.receipts
  let mut candidates : List (String × AwaitCandidate) := []
  for msg in messages.mergeSort (fun a b => ordinalUnits a.emission ≤ ordinalUnits b.emission) do
    if msg.attempt != s.attempt then continue
    if msg.emission.trimAscii.isEmpty then throw "missing emission identity"
    if (← receipt {s with receipts} msg).isSome then continue
    if s.live.lookup msg.branch != some msg.label then continue
    let some (.effect (.awaitMatch clauses _)) := blocks.lookup msg.label | continue
    let accepted ← clauses.filterM (accepts s msg)
    if accepted.isEmpty then throw "unknown contract or ineligible signal"
    for c in accepted do candidates := (msg.branch, ⟨c, some msg.emission⟩) :: candidates
    receipts := (msg, .superseded) :: receipts
  let rank : String → Nat := fun id => match handlers.lookup id with
    | some .interrupting => 0 | some .nonInterrupting => 1 | none => 2
  let order := s.live.mergeSort fun a b =>
    if rank a.1 == rank b.1 then decide (ordinalUnits a.1 ≤ ordinalUnits b.1) else decide (rank a.1 < rank b.1)
  let mut childExits := s.childExits
  let mut cancellationRequests := s.cancellationRequests
  let mut winner := s.winner
  let mut trace := s.trace
  let mut live := []
  for (id, label) in order do
    if label == s.join then
      winner := some id
      continue
    let some (.effect op) := blocks.lookup label | throw "invalid scope cursor"
    let mut target := label
    match op with
    | .awaitMatch clauses _ =>
      let mut eligible := candidates.filterMap fun (branch, c) => if branch == id then some c else none
      for c in clauses do
        if let .timer due := c.source then
          if now ≥ (← deadline due.toValuePath) then eligible := ⟨c, none⟩ :: eligible
      if let some selected := awaitWinner eligible then
        if let some name := selected.emission then
          receipts := receipts.map fun (m, r) => (m, if m.emission == name then .consumed else r)
        trace := trace ++ [(id, selected.clause.id)]
        target := selected.clause.next.target
        if handlers.lookup id == some .interrupting then
          winner := some id
          cancellationRequests := children doc s ++ cancellationRequests
          live := []
          if target != s.join then live := [(id, target)]
          break
    | .timer path next => if now ≥ (← deadline path) then target := next.target
    | .invokeOwned _ _ _ _ _ _ outcomes =>
      let results := (exits.filter fun e => e.attempt == s.attempt && e.label == label).eraseDups
      if !results.isEmpty then
        let [result] := results | throw "conflicting child outcomes"
        let some route := outcomes.find? (·.caseId == result.outcome) | throw "unknown child outcome"
        childExits := result :: childExits
        target := route.next.target
    | .durableCut next => target := next.target
    | _ => throw "unsupported scope operation"
    if target != s.join then live := (id, target) :: live
    else if (handlers.lookup id).isNone then winner := some id
  if winner.isSome then
    live := live.filter fun (_, label) => !(blocks.lookup label matches some (.effect (.awaitMatch ..)))
  if live.reverse == s.live && trace == s.trace then return s
  return {s with live := live.reverse, winner, trace, receipts, observed := some now, childExits, cancellationRequests}

end Cohesive.Portable.IR.Process.EventScope
