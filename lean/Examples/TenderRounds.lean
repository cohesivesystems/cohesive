import Examples.Shared.Carrier

/-! One carrier workflow asks the broker to revise a quote. A repeated
exchange uses a fresh occurrence even when both prices are identical. -/
namespace Rounds
open Cohesive Cohesive.Portable Cohesive.Protocol Cohesive.Infra
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

private def retained : Flow.Requirements := { delivery := .atLeastOnce, recovery := .untilSettled }

/-- The carrier asks for a specified increase in the offered price. -/
def ask := exchange "tender/ask" 1 from Freight.carrier to Freight.broker
  carrying Carrier.Price requires retained

/-- Only the broker can supply a new price. -/
def revised := exchange "tender/revised" 1 from Freight.broker to Freight.carrier
  carrying Carrier.Price requires retained

/-- A new quote returns the carrier to the decision phase. Each broker
turn has its own deadline, enforced by the conversation authority. -/
def negotiation : Conversation where
  target := ⟨"freight/negotiation", 2⟩
  initial := "offer"
  phases := [
    { name := "offer", choices := [(Freight.offer, .enter "decision")] },
    { name := "decision", choices := [
        (ask, .enter "revision"), (Freight.counter, .finish "proposed"),
        (Freight.decline, .finish "declined")] },
    { name := "revision", choices := [(revised, .enter "decision")]
      timeout := some (86400000, .finish "expired") }]

/-- Ask at most twice. The second answer must meet the minimum and
preserve the first improvement. No workflow ID or ticket is a domain input. -/
def negotiate : Workflow Carrier.Review Carrier.Decision :=
  let w : Workflow Carrier.Review Carrier.Decision := workflow "carrier/negotiate" 1 fun input => do
    require call Carrier.markReview(input.bid) {} else do
      send Freight.decline { reason := "Already reviewing" }
      return .declined
    let first ← send ask { cents := 21000 } awaiting revised else .declined
    ifBound 21000 <= first.cents then do
      send Freight.counter { cents := first.cents }
      return .ok
    else do
      let finalOffer ← send ask { cents := 20500 } awaiting revised else .declined
      ifBound 20500 <= finalOffer.cents && first.cents <= finalOffer.cents &&
          input.cents <= finalOffer.cents then do
        send Freight.counter { cents := finalOffer.cents }
        return .ok
      else do
        send Freight.decline { reason := "Insufficient revision" }
        return .declined
  { w with durability := .required }

/-- The same bid model with a different private workflow. -/
def app : Application := { Carrier.app with revision := 2, workflows := [negotiate] }

/-- Keep the existing manager approval after the final counteroffer. -/
def protocol : Except String Conversation.Deployment := do
  let tender := negotiation.followedBy "proposed" Freight.approval ⟨"freight/tender", 2⟩
    (forward := some Freight.counter)
  let p ← (tender.bind (·.compile)).mapError (Lean.toJson · |>.compress)
  let d ← p.deploy (.postgres "tenders")
  let d ← d.withApplication Freight.carrier app (.postgres Carrier.database.connection)
  d.withMailboxes [(Freight.broker, .sqlite "broker"), (Freight.manager, .sqlite "pricing")]

/-- Only the offer starts a workflow. Responses go to the exact turn. -/
def reactions : List Reaction := [
  onMessage Freight.offer as quote call Carrier.recordOffer(quote.instanceId) { cents := quote.cents },
  onMessage Freight.offer as quote start negotiate { bid := quote.instanceId, cents := quote.cents }]

/-- Retain the original carrier storage and durable process policy. -/
def deployment : Except String Deployment := do
  return { realize app Carrier.setup with participant? := some ⟨← protocol, Freight.carrier, reactions⟩ }

end Rounds

/-- Export the coordinator and its independently deployed participants. -/
def main (args : List String) : IO Unit := do
  match args with
  | ["protocol"] => IO.println (Lean.toJson (← IO.ofExcept Rounds.protocol)).compress
  | ["participant", name] =>
    IO.println (Lean.toJson (← IO.ofExcept (Carrier.participant name Rounds.protocol))).compress
  | [] => (← IO.ofExcept Rounds.deployment).exportVerified
  | _ => throw (IO.userError "expected protocol or participant NAME")
