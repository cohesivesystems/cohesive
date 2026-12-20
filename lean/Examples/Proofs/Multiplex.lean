import Examples.Multiplex
import Examples.Receivers

/-! Concrete fault schedules and channel admission checks. The general
trace and recovery theorems live in Examples.Proofs.ReliableChannel. -/
namespace Multiplex
open Cohesive.Protocol Cohesive.Protocol.Ordered Cohesive Cohesive.Portable

-- Even though both messages of stream 3 arrived, neither can be released.
-- The duplicate of position 1 costs no extra buffer slot.
#guard
  let c := run frames gap
  (c.receiver.buffered.map (·.seq)).mergeSort == [1, 2, 3] &&
    c.receiver.delivered.isEmpty && c.sender == 0

-- Same data arrivals with a separate sequence space per stream.
#guard separate == ([], [9, 10])

-- The sender and receiver can disagree about progress. A lost ACK provokes
-- another send, never a third copy of the repeated payload.
#guard
  let c := run frames lostAck
  c.receiver.delivered == frames && c.receiver.buffered.isEmpty && c.sender == 0
#guard
  let c := run frames recovered
  demux 1 c.receiver.delivered == [7, 7] && demux 3 c.receiver.delivered == [9, 10] &&
    demux 5 c.receiver.delivered == [] && c.sender == 4 &&
    c == (feedback frames).step c .timeout

-- A delayed ACK must never rewind the sender, even transiently.
#guard (run frames (recovered.dropLast)).sender == 4
#guard run ([] : List UInt8) recovered == start []

-- Losing an entire byte batch requires a new round per position.
#guard
  let bytes : List UInt8 := [0, 255]
  let lost := [.drop 0, .drop 0]
  let first := run bytes (lost ++ retryRound)
  let both := run bytes (lost ++ retryRound ++ retryRound)
  first.sender == 1 && first.receiver.delivered == [0] &&
    both.sender == 2 && both.receiver.delivered == bytes

private def single (needs : Flow.Requirements) :=
  (assess ((directions needs).take 1)).toOption

-- Safety requires no eventual delivery assumption. The stronger contract does.
#guard (single { orderedDelivery with delivery := .atMostOnce }).any fun r =>
  r.alternatives.size == 2 && r.alternatives.all (·.rejections.isEmpty)
#guard (single orderedDelivery).any fun r =>
  r.selected?.any (·.target.id == "study/clean-rounds") &&
  r.alternatives.any (fun a => a.rejections.map (·.reason) == #[.missing .reliableRetry])

-- Sharing would require independent progress, which the gap disproves.
#guard (assess (directions orderedDelivery)).toOption.any fun r =>
  r.selected?.isNone && r.alternatives.all fun a =>
    (a.rejections.filter (·.reason == .missing .independentFlows)).map (·.flow) == r.flows

#guard (single { orderedDelivery with recovery := .untilSettled }).any fun r =>
  r.selected?.isNone && r.alternatives.all fun a =>
    a.rejections.any (·.reason == .missing .durablePending)

-- Even clean rounds cannot settle the real restock command or admission.
#guard Restock.plan.toOption.any fun p =>
  carrier.toOption.any fun plan => (plan.channel.assess p.flows).toOption.any fun r =>
    r.selected?.isNone && r.alternatives.all fun a =>
      a.rejections.any (·.reason == .missing .atomicCommandReceipt) &&
      a.rejections.any (·.reason == .missing .atomicAdmissionReceipt)

end Multiplex
