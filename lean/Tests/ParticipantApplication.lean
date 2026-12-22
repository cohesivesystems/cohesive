import Examples.TenderCarrier

/-! Admission of a local receiver requires exact ownership and durable destinations. -/
open Cohesive Cohesive.Portable Cohesive.Protocol

private def admit (actions := Carrier.reactions) (role := Freight.carrier)
    (app := Carrier.app) (resource := "carrier") (durable := true) : Except String Unit := do
  let binding : ParticipantBinding := ⟨← Carrier.protocol, role, actions⟩
  discard <| binding.lower app resource durable

#guard (admit Carrier.reactions).isOk
#guard (admit [] matches .error "participant.empty")
#guard (admit (role := Freight.manager) matches .error "participant.wrongOwner")
#guard (admit (role := ⟨"freight/unknown", 1⟩) matches .error "participant.unboundRole")
#guard (admit (app := { Carrier.app with revision := 2 }) matches .error "participant.wrongOwner")
#guard (admit (resource := "other") matches .error "participant.wrongAuthority")
#guard (admit (app := { Carrier.app with repository := .atomicReceipts }) matches
  .error "participant.requiresReceipts")
#guard (admit (durable := false)).toOption.isNone
#guard (admit (Carrier.reactions ++ Carrier.reactions)).toOption.isNone

private def outbound : Reaction :=
  onMessage Freight.counter as quote call Carrier.recordOffer(quote.instanceId) { cents := quote.cents }

#guard (admit [outbound]).toOption.isNone
#guard (Carrier.protocol.bind (·.withApplication Freight.manager Carrier.app (.sqlite "other"))).toOption.isNone

open Cohesive.Protocol.Conversation

private def channel (endpoint := "desk") (ms := 5000) (limits := exchangeLimits) :=
  Carrier.protocol.bind fun d =>
    let adapter := { httpExchange with profile.capabilities := limits }
    d.participant Freight.broker endpoint ms (adapter.select exchangeFamily ({} : LoopbackHttp))

#guard (Carrier.participant "broker").isOk
#guard (Carrier.participant "manager").isOk
#guard (Carrier.participant "carrier").isOk
#guard (channel "bad/alias" matches .error "protocol.invalidEndpoint")
#guard (channel (ms := 0) matches .error "protocol.invalidTimeout")
#guard (channel (ms := maxExchangeMs + 1) matches .error "protocol.invalidTimeout")
#guard (channel (ms := maxExchangeMs)).isOk
#guard (channel (limits := { exchangeLimits with requestBytes := 1 }) matches .error "protocol.insufficientChannel")
#guard (channel (limits := { exchangeLimits with replyBytes := 1 }) matches .error "protocol.insufficientChannel")
#guard (Carrier.protocol.bind (·.participant ⟨"freight/broker", 2⟩ "desk") matches .error "protocol.unboundRole")

-- Every send must be linked even when its branch isn't taken.
open scoped Cohesive.WorkflowSyntax Cohesive.ExpressionSyntax

private def sending (message : Exchange) : Workflow Carrier.Review Carrier.Decision :=
  let w : Workflow Carrier.Review Carrier.Decision := workflow "test/send" 1 fun input => do
    require call Carrier.markReview(input.bid) {} else .declined
    send message { cents := input.cents }
    return .ok
  { w with durability := .required }

private def checkSend (message : Exchange) (expose := false) : Except String Unit :=
  let w := sending message
  let api : Api := {name := "public", endpoints := [.jsonLines "start" w]}
  let app := {Carrier.app with workflows := [w], apis := if expose then [api] else Carrier.app.apis}
  admit [onMessage Freight.offer as offer start w { bid := offer.instanceId, cents := offer.cents }]
    (app := app)

#guard (checkSend Freight.counter).isOk
#guard (checkSend Freight.offer matches .error "participant.wrongDirection")
#guard (checkSend Freight.counter true matches .error "participant.exclusiveStart")
#guard (checkSend Freight.decline).toOption.isNone
#guard (checkSend { Freight.counter with receiver := Freight.manager } matches .error "participant.wrongDirection")
#guard (checkSend { Freight.counter with target := ⟨"tender/counter", 2⟩ } matches .error "participant.unknownMessage")
#guard (admit (Carrier.reactions.take 1) matches .error "participant.missingStart")
#guard (Carrier.app.interactions.map fun g =>
  (g.edges.filterMap fun e => match e.use with
    | .stages port => some port.target
    | _ => none).toList).toOption == some [Freight.counter.target, Freight.decline.target, Freight.decline.target]

-- The sender is valid, but a decline would end the conversation before
-- the second statement. A workflow cannot spend the same ticket twice.
private def twice : Workflow Carrier.Review Carrier.Decision :=
  let w : Workflow Carrier.Review Carrier.Decision := workflow "test/twice" 1 fun input => do
    require call Carrier.markReview(input.bid) {} else .declined
    send Freight.decline { reason := "No capacity" }
    send Freight.counter { cents := input.cents }
    return .ok
  { w with durability := .required }

private def linking (w : Workflow Carrier.Review Carrier.Decision) :=
  ({ Carrier.app with workflows := [w] } : Application).lower

#guard (linking twice).toOption.isNone
#guard (linking { Carrier.reviewBid with durability := .optional }).toOption.isNone

-- Retain both directions but allow a decline only at a later stage.
-- The normal sender and shape checks alone cannot detect this.
private def laterTurn : Except String Unit := do
  let negotiation : Conversation := { Freight.negotiation with phases := [
    {name := "offer", choices := [(Freight.offer, .enter "counter")]},
    {name := "counter", choices := [(Freight.counter, .enter "decline")]},
    {name := "decline", choices := [(Freight.decline, .finish "declined")]}] }
  let p ← negotiation.compile |>.mapError (fun _ => "invalid protocol")
  let d ← p.deploy (.postgres "tenders")
  let d ← d.withApplication Freight.carrier Carrier.app (.postgres "carrier")
  let binding : ParticipantBinding := ⟨d, Freight.carrier, Carrier.reactions⟩
  discard <| binding.lower Carrier.app "carrier" true

#guard (laterTurn matches .error "participant.noReplyTurn")
