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
