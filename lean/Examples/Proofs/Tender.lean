import Examples.Tender

/-! Protocol qualification without a broker or a wall clock. -/
namespace Freight.Tests
open Cohesive Cohesive.Portable Cohesive.Protocol Cohesive.Protocol.Conversation
open scoped Cohesive.ExpressionSyntax

private def rejected (x : Except ε α) : Option ε :=
  match x with | .error e => some e | .ok _ => none

private def ticket (s : Instance) : Except Rejection Ticket := do
  let some t := s.ticket? | throw .closed
  return t

private def exercise (p : Program) : Except Rejection Bool := do
  let initial ← p.start "attempt-a" 10
  let sent := observe offer (← ticket initial) 20 "msg-1" row{ cents := 20000 }
  let waiting ← initial.accept sent
  let t ← ticket waiting
  let due := 86400020
  let response := observe counter t due "msg-2" row{ cents := 21000 }
  let expired ← waiting.accept ⟨t, due, .timeout⟩
  let proposed ← waiting.accept response
  let request := observe review (← ticket proposed) due "msg-3" row{ cents := 21000 }
  let pending ← proposed.accept request
  let snapshot ← (Lean.Json.parse pending.save.compress).mapError fun _ => Rejection.history
  let restored ← p.restore "attempt-a" snapshot
  let task ← ticket restored
  let later := due + 365 * 86400000
  let decision := observe approve task later "msg-4" ()
  let done ← restored.accept decision
  let retry ← done.accept { response with timeMs := later + 1 }
  let refused ← restored.accept (observe refuse task later "no" row{ reason := "budget" })
  let declined ← waiting.accept (observe decline t 21 "no" row{ reason := "capacity" })
  return (← waiting.deadline) == some due &&
    rejected (waiting.accept ⟨t, due - 1, .timeout⟩) == some .premature &&
    rejected (waiting.accept { response with timeMs := due + 1 }) == some .late &&
    rejected (waiting.accept { response with timeMs := 19 }) == some .clock &&
    rejected (waiting.accept { response with ticket.instanceId := "attempt-b" }) == some .wrongTarget &&
    rejected (waiting.accept { response with ticket.protocol.revision := 2 }) == some .wrongTarget &&
    rejected (waiting.accept { response with ticket.position := 9 }) == some .wrongTarget &&
    rejected (waiting.accept decision) == some .wrongTarget &&
    rejected (waiting.accept { decision with ticket := t }) == some .unexpected &&
    rejected (waiting.accept ⟨t, 30, .message ⟨"bad", carrier, counter.target, .null, none, none⟩⟩) == some .malformed &&
    rejected (waiting.accept (observe counter t 30 "huge" row{ cents := 2^63 })) == some .malformed &&
    rejected (waiting.accept { response with input := .message ⟨"bad", broker, counter.target, .null, none, none⟩ }) ==
      some .wrongSender &&
    expired.state == .finish "expired" && rejected (expired.accept response) == some .stale &&
    rejected (proposed.accept ⟨t, due, .timeout⟩) == some .stale &&
    rejected (proposed.accept (observe review request.ticket due "msg-3" row{ cents := 21001 })) ==
      some .changedPayload &&
    rejected (restored.accept ⟨task, later, .timeout⟩) == some .premature &&
    (← restored.deadline).isNone && done.state == .finish "approved" && done.ticket?.isNone &&
    declined.state == .finish "declined" && refused.state == .finish "refused" &&
    retry.save == done.save && retry.history.size == 4 &&
    rejected (done.accept (observe counter t due "msg-2" row{ cents := 21001 })) == some .conflict &&
    rejected (restored.accept (observe approve task later "msg-2" ())) == some .conflict &&
    rejected (p.restore "attempt-b" snapshot) == some .history &&
    rejected (p.restore "attempt-a" (Lean.toJson (p, pending.id, 10, #[sent, sent]))) == some .history &&
    rejected (p.restore "attempt-a" (Lean.toJson (p, pending.id, 10, #[response, sent]))) == some .history &&
    rejected (initial.accept { sent with timeMs := 2^63-1 }) == some .clock

#guard realize.toOption.any fun r => (exercise r.program).toOption == some true
#guard realize.toOption.any fun r =>
  r.program.roles.size == 3 && r.program.flows.size == 6 && r.dependencies.length == 3 &&
    r.dependencies.any (·.channel == Multiplex.datagrams.target)

private def looping : Conversation := {
  target := ⟨"study/review-loop", 1⟩
  initial := "check"
  phases := [{ name := "check"
               choices := [(review, .enter "check"), (approve, .finish "approved")] }]
}

private def loop (p : Program) : Except Rejection Bool := do
  let s ← p.start "loop" 0
  let tick := observe review (← ticket s) 0 "query" row{ cents := 12 }
  let s' ← s.accept tick
  let early := observe approve (← ticket s) 1 "old" ()
  let done ← s'.accept (observe approve (← ticket s') 1 "new" ())
  return rejected (s'.accept early) == some .stale && done.state == .finish "approved" &&
    (← s'.accept tick).save == s'.save

#guard looping.compile.toOption.any fun p => (loop p).toOption == some true
#guard rejected (negotiation.followedBy "missing" approval ⟨"test", 1⟩) ==
  some (.missingOutcome "missing")
#guard rejected (negotiation.followedBy "proposed" approval ⟨"test", 1⟩ (forward := some decline)) ==
  some (.invalidForward "request")
#guard rejected (negotiation.followedBy "expired" approval ⟨"test", 1⟩ (forward := some counter)) ==
  some (.invalidForward "request")
#guard rejected { negotiation with initial := "decision" }.compile == some (.stranded "offer")
#guard rejected { looping with phases :=
  [{ name := "check", choices := [(review, .enter "check")] }] }.compile == some (.stranded "check")
#guard rejected { looping with phases :=
  [{ name := "check", choices := [(review, .enter "unknown")] }] }.compile == some (.invalidPhase "unknown")
#guard rejected { looping with phases :=
  [{ name := "check", choices := [(review, .finish "x")], timeout := some (0, .finish "y") }] }.compile ==
    some (.invalidPhase "check")
#guard rejected { looping with phases :=
  [{ name := "check", choices := [(review, .finish "x"), (review, .finish "y")] }] }.compile ==
    some (.invalidMessage review.target)
#guard rejected { looping with phases := [{ name := "check", choices := [
  (review, .finish "x"), ({ approve with sender.revision := 2 }, .finish "y")] }] }.compile ==
    some (.identity manager)

private def verify (lower : Protocol.Plan) (p : Program) : Bool := Id.run do
  let supply := [Supply.composed lower, .native mailbox]
  let bind := p.realize journal supply
  let some plan := (bind routes).toOption | return false
  let some reversed := (p.realize journal supply.reverse routes.reverse).toOption | return false
  let unsupported := { mailbox with variants := mailbox.variants.map fun v =>
    { v with facilities := [.reliableRetry] } }
  let weak := p.realize journal [.native unsupported, .composed lower] routes
  let some (.channel (.insufficient _ _ gaps)) := rejected weak | return false
  return Lean.toJson plan == Lean.toJson reversed &&
    gaps.contains (.missing .durablePending) && gaps.contains (.missing .independentFlows) &&
    rejected (bind routes.tail) == some (.coverage offer.target) &&
    rejected (bind (routes ++ routes)) == some (.coverage approve.target) &&
    rejected (p.realize { journal with evidence.revision := 0 } supply routes) == some .custody &&
    (bind ((⟨"extra", 1⟩, Multiplex.packets) :: routes)).toOption.isNone

#guard Multiplex.carrier.toOption.any fun lower => realize.toOption.any fun r => verify lower r.program
#guard tender.toOption.any fun c =>
  let flipped := { c with phases := c.phases.reverse.map fun (p : Phase Exchange) => { p with choices := p.choices.reverse } }
  flipped.compile.toOption.any fun p =>
    c.compile.toOption.any fun original => Lean.toJson p == Lean.toJson original

-- A carrier shared indirectly across two different plans must support
-- multiplexing too. Neither endpoint protocol needs it when used alone.
private def sharedLower : Except Protocol.Error (List Dependency) := do
  let a ← Multiplex.carrier
  let b ← Protocol.compile ⟨"study/other-carrier", 1⟩
    [.native Multiplex.datagrams] [Multiplex.reliable]
  let some r := realize.toOption | throw (.invalidReference offer.target)
  let some f := r.program.flows.find? (·.declaration.target == offer.target)
    | throw (.invalidReference offer.target)
  dependenciesFor r.program.target [.composed a, .composed b]
    [[(⟨a.target, Multiplex.reliable.target⟩, f)], [(⟨b.target, Multiplex.reliable.target⟩, f)]]

#guard rejected sharedLower == some (.insufficient offer.target Multiplex.packets
  #[.missing .independentFlows])

-- An exact target alone cannot bless changed semantics.
#guard tender.toOption.any fun c =>
  let changed := { c with phases := c.phases.map fun (p : Phase Exchange) =>
    { p with timeout := p.timeout.map fun (ms, next) => (ms+1, next) } }
  changed.compile.toOption.any fun p => realize.toOption.any fun r =>
    (r.program.start "case" 0).toOption.any fun s =>
      rejected (p.restore "case" s.save) == some .history

end Freight.Tests
