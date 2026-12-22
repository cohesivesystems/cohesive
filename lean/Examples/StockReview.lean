import Cohesive.Syntax.Protocol
import Examples.Shared.LocalInfra
import Cohesive.Protocol.Reaction

/-! A review can be running before the manager opens a conversation. The
receiver declares how each exchange addresses an existing wait. -/
namespace StockReview
open Cohesive Cohesive.Portable Cohesive.Protocol Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

/-- The reviewer may only submit a decision to the inventory service. -/
def manager : IR.Ref := ⟨"stock/manager", 1⟩
/-- The inventory service owns the outstanding waits. -/
def inventoryRole : IR.Ref := ⟨"stock/inventory", 1⟩
/-- The workflow receives the complete typed decision. -/
def decision := exchange "stock/decision" 1 from manager to inventoryRole
  carrying (shape { workflowId : text, registration : text, approved : flag, valid : flag })
  requires { delivery := .atLeastOnce }
/-- A notice needs only the address. -/
def acknowledged := exchange "stock/ack" 1 from manager to inventoryRole
  carrying (shape { workflowId : text, registration : text })
  requires { delivery := .atLeastOnce }

/-- Inventory can publish a task with the return address of the active wait. -/
def ask := exchange "stock/ask" 1 from inventoryRole to manager
  carrying (shape { orderId : text })
  requires { delivery := .atLeastOnce }

/-- A response to a specific review needs only the domain decision. -/
def answer := exchange "stock/answer" 1 from manager to inventoryRole
  carrying (shape { approved : flag })
  requires { delivery := .atLeastOnce }

/-- An independent notification can identify an order by its business key. -/
def released := exchange "stock/released" 1 from manager to inventoryRole
  carrying (shape { order : text })
  requires { delivery := .atLeastOnce }

/-- Each review message is an independently identifiable exchange. -/
def reviewProtocol : Conversation where
  target := ⟨"stock/review", 1⟩
  initial := "open"
  phases := [
    {name := "open", choices := [
      (ask, .enter "reply"), (released, .finish "released"),
      (decision, .finish "submitted"), (acknowledged, .finish "acknowledged")]},
    {name := "reply", choices := [(answer, .finish "answered")]}]

/-- Immutable correlation key and deadline in Unix milliseconds. -/
def Input := shape { orderId : text, dueAt : integer }
/-- Expiry and a negative decision have distinct meanings. -/
def Result := enum "stock/result" 1 { approved, declined, expired }

open Workflow.Script

/-- Eligibility and the business decision belong to the workflow. -/
def review : Workflow Input Result :=
  let w : Workflow Input Result := workflowOf "stock/approval" 1 location% do
    awaitMatch {retentionMs := 60000} [
      onSignal "decision" 1 decision.target decision.fields (fun reply => do
        Workflow.Script.requireBound (reply.select (path% approved)) (Result.member "declined")
        return Result.member "approved") (.payload (path% valid)),
      onSignal "answer" 2 answer.target answer.fields (fun reply => do
        Workflow.Script.requireBound (reply.select (path% approved)) (Result.member "declined")
        return Result.member "approved"),
      onSignal "release" 3 released.target released.fields (fun _ => pure (Result.member "approved")),
      onTimer "close" 4 (path% dueAt) (pure (Result.member "expired"))]
  { w with durability := .required }

/-- Acknowledgement has no decision payload. -/
def ReceiptResult := enum "stock/receiptResult" 1 { received, expired }

/-- A notice can also satisfy the simpler payload-free await form. -/
def receipt : Workflow Input ReceiptResult :=
  let w : Workflow Input ReceiptResult := workflow "stock/receipt" 1 fun input => do
    await acknowledged.target until input.dueAt retainMs 60000 else fail .expired
    return .received
  { w with durability := .required }

/-- Protocol delivery cannot mint a workflow or choose its successor. -/
def reactions : List Reaction := [
  onMessage decision as msg resume review(msg.workflowId, msg.registration),
  onMessage acknowledged as msg resume receipt(msg.workflowId, msg.registration),
  onMessage answer resume review via reply,
  onMessage released as msg resume review matching input => input.orderId == msg.order]

/-- The manager receives a projected request and a fresh protocol ticket.
Only the decision goes into the payload. The caller supplies a stable
emission ID for retries and the scheduler owns the observation time. -/
def answerReview (request : Conversation.Message) (ticket : Conversation.Ticket)
    (now : Nat) (id : String) (approved : Bool) : Except String Conversation.Observation := do
  unless request.flow == ask.target do throw "protocol.unexpected"
  let address ← request.replyAddress answer
  address.reply ticket now id row{ approved := approved }

/-- Start each workflow independently of the review protocol. -/
def app : Application := { service with
  id := "stock/service", revision := 1, workflows := [review, receipt]
  apis := [{name := "inventory", endpoints := [.jsonLines "review" review, .jsonLines "receipt" receipt]}] }

/-- The independent coordinator uses SQLite. Only local acceptance needs
to share the PostgreSQL journal with the target workflow. -/
def deployment : Except String Deployment := do
  let p ← reviewProtocol.compile |>.mapError (Lean.toJson · |>.compress)
  let d ← p.deploy (.sqlite "reviews")
  let protocol ← d.withApplication inventoryRole app (.postgres database.connection)
  let setup := { localInfra with
    id := "stock/deployment"
    processes := .postgres database
    admission := { capacity := 100 } }
  return { realize app setup with participant? := some ⟨protocol, inventoryRole, reactions⟩ }

end StockReview

/-- Compile a participant deployment with the embedded conversation. -/
def main : IO Unit := do
  (← IO.ofExcept StockReview.deployment).exportVerified
