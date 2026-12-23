import Examples.Multiplex

/-! A carrier has one day to counter or decline. A manager can take as
long as needed to consider a proposed rate. These are observable exchanges,
independent of the three participants' internal implementations. -/
namespace Freight
open Cohesive Cohesive.Portable Cohesive.Protocol
open scoped Cohesive.ExpressionSyntax

/-- Owner of the tender. -/
def broker : IR.Ref := ⟨"freight/broker", 1⟩
/-- External participant. -/
def carrier : IR.Ref := ⟨"freight/carrier", 1⟩
/-- Human role assigned by a separate authorization policy. -/
def manager : IR.Ref := ⟨"freight/pricing-manager", 1⟩

private def retained : Flow.Requirements := { delivery := .atLeastOnce, recovery := .untilSettled }
private def price := shape { cents : integer }
private def reason := shape { reason : text }

/-- Offer over a composed ordered session. -/
def offer := exchange "tender/offer" 1 from broker to carrier
  carrying price requires { delivery := .atLeastOnce, ordering := .total }
/-- A proposed rate does not itself authorize that rate. -/
def counter := exchange "tender/counter" 1 from carrier to broker
  carrying price requires retained
/-- A carrier can refuse before its deadline. -/
def decline := exchange "tender/decline" 1 from carrier to broker
  carrying reason requires retained
/-- Establish a task for the human role. -/
def review := exchange "rate/review" 1 from broker to manager
  carrying price requires retained
/-- Approval is tied to the exact outstanding task. -/
def approve := exchange "rate/approve" 1 from manager to broker
  carrying .nil requires retained
/-- Refusal is also a conclusive response. -/
def refuse := exchange "rate/refuse" 1 from manager to broker
  carrying reason requires retained

/-- Timeout says only that no response was admitted on time. -/
def negotiation : Conversation := {
  target := ⟨"freight/negotiation", 1⟩
  initial := "offer"
  phases := [
    { name := "offer", choices := [(offer, .enter "decision")] },
    { name := "decision"
      choices := [(counter, .finish "proposed"), (decline, .finish "declined")]
      timeout := some (86400000, .finish "expired") }
  ]
}

/-- No timer can manufacture an approval. -/
def approval : Conversation := {
  target := ⟨"freight/approval", 1⟩
  initial := "request"
  phases := [
    { name := "request", choices := [(review, .enter "review")] },
    { name := "review"
      choices := [(approve, .finish "approved"), (refuse, .finish "refused")] }
  ]
}

/-- Only a counteroffer enters pricing review. -/
def tender := negotiation.followedBy "proposed" approval ⟨"freight/tender", 1⟩ (forward := some counter)

/-- Assumed capabilities of a shared durable mailbox, independent of time spent in review. -/
def mailbox : Channel := {
  target := ⟨"study/mailbox", 1⟩
  variants := [{ target := ⟨"study/retained", 1⟩, evidence := ⟨"study/mailbox-contract", 1⟩
                 facilities := [.reliableRetry, .independentFlows, .durablePending] }]
}

/-- Explicit state custody, independent of both channels. -/
def journal : Conversation.Journal := ⟨⟨"study/tenders", 1⟩, ⟨"study/recoverable-waits", 1⟩⟩

/-- Resolve the quoted direction over a lower protocol and all responses over the mailbox. -/
def routes : List (IR.Ref × Protocol.Route) :=
  (offer.target, ⟨Multiplex.network, Multiplex.reliable.target⟩) ::
    [counter, decline, review, approve, refuse].map fun e =>
      (e.target, ⟨mailbox.target, ⟨"study/retained", 1⟩⟩)

/-- Inspect all three participants, six typed flows, and the transitive datagram dependency. -/
def realize : Except Conversation.Problem Conversation.Realization := do
  let p ← (← tender).compile
  let lower ← Multiplex.carrier.mapError Conversation.Problem.channel
  p.realize journal [.native mailbox, .composed lower] routes

end Freight
