import Examples.TenderCarrier

/-! Admission of a local receiver requires exact ownership and durable destinations. -/
open Cohesive Cohesive.Portable Cohesive.Protocol

private def admit (actions := Carrier.reactions) (role := Freight.carrier)
    (app := Carrier.app) (resource := "carrier") (durable := true) : Except String Unit := do
  let binding : ParticipantBinding := ⟨← Carrier.protocol, role, actions⟩
  discard <| binding.lower app resource durable

#guard (admit Carrier.reactions).isOk
#guard (admit [] matches .error "participant.empty")
#guard (admit (role := Freight.manager) matches .error "participant.unboundRole")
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
