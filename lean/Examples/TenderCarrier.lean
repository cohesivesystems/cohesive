import Examples.Tender
import Cohesive.Deployment

/-! The carrier tracks a quote and schedules pricing work locally. Neither
the broker nor the decision authority can commit carrier business state. -/
namespace Carrier
open Cohesive Cohesive.Portable Cohesive.Protocol Cohesive.Infra Cohesive.Storage
open scoped Cohesive.RelationSyntax Cohesive.Entity Cohesive.ExpressionSyntax Cohesive.TransitionSyntax Cohesive.WorkflowSyntax

/-- One carrier file per tender, created by enrollment. -/
def Bid := entitySchema "carrier/bid" 1 {
  id : text, partition : text, offered : integer, reviewing : flag
} identifiedBy id partitionedBy partition

/-- The quoted amount, in cents. -/
def Price := shape { cents : integer }

/-- The workflow addresses the existing tender. -/
def Review := shape { bid : text, cents : integer }

/-- Repeated offers can be declined by the domain independently of transport retries. -/
def Decision := enum "carrier/decision" 1 { ok, declined }

/-- Retain the quote on the carrier's own entity. -/
def recordOffer : Transition Bid Price Decision :=
  transition "carrier/record" 1 fun bid quote => do
    require bid.offered == 0 else .declined
    set offered := quote.cents
    return .ok

/-- The durable workflow runs this command after its admission commits. -/
def markReview : Transition Bid Shape.nil Decision :=
  transition "carrier/mark" 1 fun bid _ => do
    require bid.reviewing == false else .declined
    set reviewing := true
    return .ok

/-- Inspect the two independently observable milestones. -/
def status := query Bid "carrier/status" 1 {
  select { offered := entity.offered, reviewing := entity.reviewing }
}

/-- The participant can reach private operations without public command routes. -/
def bids := entityModule Bid {
  invariant := transitionExpr% true
  transitions := [recordOffer, markReview]
  queries := [status]
}

/-- Review the quote and stage an immediate response to the broker.
A successful local return says nothing about coordinator acceptance. -/
def reviewBid : Workflow Review Decision :=
  let w : Workflow Review Decision := workflow "carrier/review" 2 fun input => do
    require call markReview(input.bid) {} else do
      send Freight.decline { reason := "Already reviewing" }
      return .declined
    ifBound 20000 <= input.cents && input.cents <= 100000000 then do
      send Freight.counter { cents := input.cents + 1000 }
      return .ok
    else do
      send Freight.decline { reason := "Outside pricing range" }
      return .declined
  { w with durability := .required }

/-- The carrier owns one public read and private handlers. -/
def app : Application where
  id := "carrier/service"
  revision := 1
  partition := "local"
  repository := .durableReceipts
  entities := [bids]
  workflows := [reviewBid]
  apis := [{ name := "carrier", endpoints := [.get "status" "/bids/{id}" status] }]

/-- PostgreSQL owns the carrier's inbox, entities, receipts and process starts. -/
def database : Infra.Postgres where
  connection := "carrier"
  version := 17
  durability := .synchronous
  isolation := .readCommitted

/-- The coordinator uses a separate database. -/
def protocol : Except String Conversation.Deployment := do
  let p ← (Freight.tender.bind (·.compile)).mapError (Lean.toJson · |>.compress)
  let d ← p.deploy (.postgres "tenders")
  let d ← d.withApplication Freight.carrier app (.postgres database.connection)
  d.withMailboxes [(Freight.broker, .sqlite "broker"), (Freight.manager, .sqlite "pricing")]

/-- Export the independently configured role alongside the original decision
journal contract. These aliases resolve inside each participant process. -/
def participant (name : String) : Except String (Conversation.ExternalParticipant Lean.Json) := do
  let d ← protocol
  match name with
  | "broker" => d.participant Freight.broker "offers"
  | "carrier" => d.participant Freight.carrier "bids"
  | "manager" => d.participant Freight.manager "approvals" (timeoutMs := 10000)
  | _ => throw "unknown tender participant"

/-- Both reactions are independent obligations of an accepted offer. -/
def reactions : List Reaction := [
  onMessage Freight.offer as quote call recordOffer(quote.instanceId) { cents := quote.cents },
  onMessage Freight.offer as quote start reviewBid { bid := quote.instanceId, cents := quote.cents }]

/-- Enroll bids before receiving offers. -/
def setup : Infrastructure where
  id := "carrier/local"
  revision := 1
  resources := [.postgres database]
  entities := .optimistic
  processes := .postgres database
  admission := { capacity := 1000 }
  imports := dataImport {
    sources { bids : collection (shape { id : text }) }
    seed Bid from bids as b {
      id := b.id
      offered := 0
      reviewing := false
    }
  }

/-- Only this deployment may confirm receipts for the carrier. -/
def deployment : Except String Deployment := do
  return { realize app setup with participant? := some ⟨← protocol, Freight.carrier, reactions⟩ }

end Carrier

/-- Export the coordinator contract or the verified carrier application. -/
def main (args : List String) : IO Unit := do
  match args with
  | ["protocol"] => IO.println (Lean.toJson (← IO.ofExcept Carrier.protocol)).compress
  | ["participant", name] => IO.println (Lean.toJson (← IO.ofExcept (Carrier.participant name))).compress
  | [] => (← IO.ofExcept Carrier.deployment).exportVerified
  | _ => throw (IO.userError "expected protocol or participant NAME")
