import Examples.Protocols
import Examples.Proofs.Outbox

/-! Qualification of both channel layers and crash scenarios for a real
restock invocation. No provider or application state is mutated. -/
namespace Restock.Protocols
open Cohesive Cohesive.Portable Cohesive.Protocol Multiplex

private def check (p : Protocol) (supply := datagrams) :=
  Protocol.compile network [.native supply] [p]

private def reason : Except Protocol.Error Protocol.Plan → Option Protocol.Error
  | .error e => some e
  | .ok _ => none

-- Only typed, scoped traffic can enter the protocol, on both directions.
#guard reason (check { reliable with feedback.variant.revision := 9 }) ==
  some (.unknownVariant { packets with variant.revision := 9 })
#guard reason (check { reliable with data.channel.revision := 2 }) ==
  some (.unresolved { packets.channel with revision := 2 })
#guard reason (check { reliable with feedback.channel := network }) == some (.recursive network)
#guard reason (check { reliable with progress := some ⟨"stale", 0⟩ }) ==
  some (.invalidReference ⟨"stale", 0⟩)

private def unscoped : Channel := { datagrams with
  variants := datagrams.variants.map fun v => { v with facilities := [.reliableRetry] } }
#guard reason (check reliable { datagrams with payload := .invocation }) ==
  some (.packetRequired packets)
#guard reason (check reliable unscoped) == some (.unscoped packets)
#guard (Protocol.compile network [.native datagrams, .native datagrams] [reliable]).toOption.isNone
#guard (Protocol.compile network [.native datagrams] [reliable, reliable]).toOption.isNone
#guard carrier.toOption.any fun lower =>
  (Protocol.compile network [.native datagrams] [reliable, sequenced]).toOption.any fun reversed =>
    Lean.toJson lower == Lean.toJson reversed

-- A second packet profile is valid alone but incompatible with the
-- forward path, including when the conflicting pin is two levels down.
private def other : Protocol.Route := { packets with variant := ⟨"study/other", 1⟩ }
private def alternatives : Channel := { datagrams with
  variants := datagrams.variants ++ datagrams.variants.map fun v => { v with target := other.variant } }

#guard (check { reliable with data := other, feedback := other } alternatives).isOk
#guard reason (check { reliable with feedback := other } alternatives) ==
  some (.incompatible packets other)
#guard carrier.toOption.any fun lower =>
  let inputs := [.composed lower, .native alternatives]
  let bad := { handoff with feedback := other }
  reason (Protocol.compile ⟨"test", 1⟩ inputs [bad]) == some (.incompatible packets other) &&
    reason (Protocol.compile datagrams.target inputs [handoff]) == some (.recursive datagrams.target) &&
    (Protocol.compile ⟨"test", 1⟩ inputs [{ handoff with feedback := packets }]).isOk

-- Lower retry evidence cannot establish eventual relay service. Conversely
-- a receipt cannot retroactively supply ordering or a joint transaction.
#guard carrier.toOption.any fun lower =>
  let p := { handoff with progress := none }
  (Protocol.compile ⟨"test", 1⟩ [.composed lower] [p]).toOption.any fun output =>
    output.channel.variants.any fun v => !v.facilities.contains .reliableRetry

#guard delivery.toOption.any fun output =>
  output.bindings.any fun b =>
    b.dependencies.map (·.channel) == [network, datagrams.target] &&
    b.dependencies.map (·.construction) == [some reliable, none] &&
    b.variant.ordering == .unordered && !b.variant.facilities.contains .scopedDelivery

-- A direct value flow has no invocation evidence. It cannot select this
-- channel even when the requested delivery guarantees are otherwise met.
#guard delivery.toOption.any fun output =>
  let calls := flows {
    "test/call" 1 from (.workflow Benchmark.fulfill) to (.transition Benchmark.takeStock)
      { delivery := .protocolExactlyOnce }
  }
  Benchmark.service.interactions.toOption.any fun g =>
    (g.linkFlows calls).toOption.any fun fs =>
      [output.channel, Infra.retainedChannel .hostLocal].all fun channel =>
        (channel.assess fs).toOption.any fun report =>
          report.selected?.isNone && report.alternatives.all fun a =>
            a.rejections.any (·.reason == .invocationRequired)

#guard reason (Protocol.compile network [.native datagrams]
  [reliable, { sequenced with rule := handoff.rule }]) == some (.mixedPayload network)

-- At the inbox boundary an individual durable delivery is supportable.
-- The restock command needs one more premise across the two authorities.
private def assess (d : RelationalFlow) := do
  let p ← delivery.toOption
  let linked ← (app.linkFlows [d]).toOption
  (p.channel.assess linked.flows).toOption

private def receiveOnly := flow "restock/receive" 1
  from reservationEvents through classifyDemand as sample
  to recordDemand(sample.sku) { units := sample.units, bulk := sample.bulk }
  requires { delivery := .protocolExactlyOnce, recovery := .untilSettled }

#guard (assess receiveOnly).any (·.selected?.isSome)
#guard (assess samples).any fun r => r.selected?.isNone && r.alternatives.any fun a =>
  a.rejections.map (·.reason) == #[.missing .atomicCommandReceipt]
#guard (assess depleted).any fun r => r.selected?.isNone && r.alternatives.any fun a =>
  a.rejections.map (·.reason) == #[.missing .atomicAdmissionReceipt]

-- Confirmed transport of a request cannot stand in for the return trip.
#guard (request 7).toOption.any fun i =>
  let gap := lostResponse i
  let done := resume gap
  gap.sender.isSome && gap.receiver.any (i.sameReplay ·) && gap.wire.isEmpty &&
    done.sender.isNone && done.receiver.any (i.sameReplay ·) && done.wire.isEmpty

-- Lose the response after durable acceptance. The retry returns the
-- retained entry. Duplicated data and delayed feedback cannot reapply it.
#guard (request 7).toOption.any fun i =>
  let initial := handoff.rule.run Unit i [.timeout, .deliver 0]
  let final := Outbox.run (Outbox.restart initial)
    [.timeout, .duplicate 0, .deliver 0, .deliver 1, .deliver 1, .deliver 0]
  initial.sender.isSome && initial.receiver.any (i.sameReplay ·) &&
    final.sender.isNone && final.receiver.any (i.sameReplay ·) && final.wire.isEmpty

-- Reusing the occurrence ID with changed content cannot acknowledge or
-- overwrite either side, even with a positive stale response.
#guard (request 7).toOption.any fun old => (request 8).toOption.any fun altered =>
  let c := { Outbox.start altered with receiver := some old }
  let attempt := Outbox.run c [.timeout, .deliver 0]
  let result := Outbox.run attempt [.deliver 0]
  old.key == altered.key && !old.sameReplay altered &&
    result.sender.any (altered.sameReplay ·) && result.receiver.any (old.sameReplay ·) &&
    (Outbox.feedback.confirm (some altered) (.stored old)).isSome &&
    match attempt.wire with
    | [.ack (.conflict key)] => key == old.key
    | _ => false

end Restock.Protocols
