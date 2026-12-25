import Examples.TenderRounds

/-! Responses are participant ports. Only the waiting continuation may
consume its own reply, even if another declaration has the same schema. -/
open Cohesive Cohesive.Portable Cohesive.Protocol
open scoped Cohesive.WorkflowSyntax Cohesive.ExpressionSyntax

private def admit (app : Application) (actions : List Reaction) : Except String Unit := do
  let b : ParticipantBinding := ⟨← Rounds.protocol, Freight.carrier, actions⟩
  discard <| b.lower app "carrier" true

#guard (admit Rounds.app Rounds.reactions).isOk
#guard (Rounds.app.interactions.map fun g =>
  (g.edges.filterMap fun e => match e.use with
    | .awaitsTurn sent response next => some (sent, response.target, next.target)
    | _ => none).toList).toOption.any fun turns =>
    turns.length == 2 && turns.all (fun (s,r,_) => s == Rounds.ask.target && r == Rounds.revised.target)
      && (turns.map (·.2.2)).eraseDups.length == 2

private def testTurn (response : Exchange) (alsoStart := false)
    (request := Rounds.ask) : Except String Unit :=
  let body : Workflow Carrier.Review Carrier.Decision := workflow "test/round" 1 fun input => do
    require call Carrier.markReview(input.bid) {} else .declined
    let _quote ← send request { cents := input.cents } awaiting response else .declined
    send Freight.counter { cents := input.cents }
    return .ok
  let w : Workflow Carrier.Review Carrier.Decision := {body with durability := .required}
  let second := onMessage Rounds.revised as r start w { bid := r.instanceId, cents := r.cents }
  let start := onMessage Freight.offer as r start w { bid := r.instanceId, cents := r.cents }
  admit {Rounds.app with workflows := [w]} (if alsoStart then [start, second] else [start])

#guard (testTurn Rounds.revised).isOk
-- The peer and layout agree, but a counteroffer advances to manager review.
#guard (testTurn Rounds.revised (request := Freight.counter) matches .error "participant.noReplyTurn")
#guard (testTurn Rounds.revised true matches .error "participant.ambiguousReply")
#guard (testTurn Freight.offer matches .error "participant.ambiguousReply")
#guard (testTurn Rounds.ask matches .error "participant.invalidReplyPort")
#guard (testTurn { Rounds.revised with target := ⟨"tender/revised", 2⟩ }
  matches .error "participant.unknownMessage")
