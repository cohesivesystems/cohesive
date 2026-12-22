import Examples.Shared.LocalInfra

/-! A payment in flight must settle before cancellation can close the order. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax
open Workflow.Script

namespace Settlement
def Charge := shape { cents : integer }
def Receipt := shape { authorization : text, cents : integer }
def Refusal := shape { reason : text }
def Result := enum "payment/result" 1 { paid => "Paid", refused => "Refused",
  expired => "Expired", released => "Released", unresolved => "Unresolved" }

def approved : ReplyCase := { contract := ⟨"payment/approved", 1⟩, outcome := "approved", row := Receipt }
def denied : ReplyCase := { contract := ⟨"payment/denied", 1⟩, outcome := "denied", row := Refusal }
def reversed : ReplyCase := { contract := ⟨"payment/reversed", 1⟩, outcome := "reversed", row := Receipt }
def blocked : ReplyCase := { contract := ⟨"payment/blocked", 1⟩, outcome := "blocked", row := Refusal }
def authorize : Workflow.Script.Protocol := {
  contract := ⟨"payment/authorize", 1⟩, row := Charge, responses := [approved, denied] }
def release : Workflow.Script.Protocol := {
  contract := ⟨"payment/release", 1⟩, row := Receipt, responses := [reversed, blocked] }

def checkout : Workflow Charge Result := workflow "payment/checkout" 1 fun order => do
  settleRequest authorize { cents := order.cents } withinMs 60000 result approved refusals [denied] {
    onSettled as payment => do
      ifSettled payment as receipt then do
        requireBound receipt.cents == order.cents else .refused
        return .paid
      else do
        return .refused
    onCancel as payment => do
      ifSettled payment as receipt then do
        request release { authorization := receipt.authorization, cents := receipt.cents } withinMs 10000 {
          onOutcome reversed as ack => do return .released
          onCancel => do
            ifBound ack.authorization == receipt.authorization && ack.cents == receipt.cents then do
              return .released
            else do
              abort .unresolved
          onOutcome blocked => do abort .unresolved
          onCancel => do abort .unresolved
          onTimeout => do abort .unresolved
        }
      else do
        return .released
    onTimeout => do return .expired
  }

example : Workflow Charge Result := by
  fail_if_success
    exact workflow "payment/incomplete" 1 fun order => do
      request authorize { cents := order.cents } withinMs 60000 {
        onOutcome approved => do return .paid
        onCancel => do return .released
        onOutcome denied => do return .refused
        onTimeout => do return .expired
      }
  fail_if_success
    exact workflow "payment/incomplete-refusals" 1 fun order => do
      settleRequest authorize { cents := order.cents } withinMs 1000 result approved refusals [blocked] {
        onSettled as _value => do return .paid
        onCancel as _value => do return .released
        onTimeout => do return .expired
      }
  exact checkout

def durable := { checkout with durability := .required }
def payment : ChildProtocol Charge Result := {
  child := durable, contract := ⟨"payment/member", 1⟩,
  mapping := ⟨"success", "fault", "stopped", "timeout"⟩ }

def Decision := enum "payment/decision" 1 { paid => "Paid", refused => "Refused" }
/-- Each provider owns a distinct receipt even when the amounts coincide. -/
def both : Workflow Charge Decision := workflow "payment/both" 1 fun order => do
  settleGroup payment ["deposit" { cents := order.cents }, "fee" { cents := 10 }] accept .paid {
    joined => do return .paid
    failed => do return .refused
  }

def Checkout := shape { cents : integer, withdraw : flag }
def CheckoutResult := enum "payment/scopedResult" 1 {
  paid => "Paid", declined => "Declined", review => "Review", withdrawn => "Withdrawn" }

/-- Later charges depend on the earlier authorizations. A failed release
leaves the earlier authorizations intact for manual intervention. -/
def staged : Workflow Checkout CheckoutResult := workflow "payment/staged" 1 fun order => do
  compensationScope "checkout" [
    "reserve" payment ["deposit" { cents := order.cents }, "tax" { cents := 10 }]
      accept .paid receipt approved ack reversed,
    "dispatch" payment ["carrier" { cents := 20 }, "insurance" { cents := 30 }]
      accept .paid receipt approved ack reversed,
    "finish" payment ["a" { cents := 40 }, "b" { cents := 50 }, "c" { cents := 60 }]
      accept .paid receipt approved ack reversed] {
    completed => do return .paid
    refused => do return .declined
    intervention => do return .review
    compensateWhen order.withdraw => do return .withdrawn
  }

/-- Keep stock while reversing a provisional bundle. The replacement
transfers to checkout and remains reversible until booking succeeds. -/
def nestedCheckout : Workflow Checkout CheckoutResult := workflow "payment/nested" 1 fun order => do
  compensationScope "checkout" [
    step "reserve" payment { cents := order.cents } accept .paid receipt approved ack reversed,
    nested "provisional" [
      "bundle" payment ["a" { cents := 10 }, "b" { cents := 20 }]
        accept .paid receipt approved ack reversed,
      nested "extra" [
        step "addon" payment { cents := 30 } accept .paid receipt approved ack reversed
      ] complete
    ] compensate,
    nested "replacement" [
      step "charge" payment { cents := 40 } accept .paid receipt approved ack reversed
    ] complete,
    step "book" payment { cents := 50 } accept .paid receipt approved ack reversed] {
    completed => do return .paid
    refused => do return .declined
    intervention => do return .review
    compensateWhen order.withdraw => do return .withdrawn
  }

def nestedPayment := {nestedCheckout with durability := .required}
def scopedPayment := {staged with durability := .required}
def grouped := {both with durability := .required}
def api : Api where
  name := "payments"
  endpoints := [.jsonLines "pay" durable, .jsonLines "payBoth" grouped, .jsonLines "staged" scopedPayment,
    .jsonLines "nested" nestedPayment]
def app : Application := { service with
  id := "payment/service", revision := 1, workflows := [durable, grouped, scopedPayment, nestedPayment], apis := [api] }
def deployment := realize app { localInfra with
  id := "payment/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
#guard app.processModels.isOk
end Settlement

def main : IO Unit := Settlement.deployment.exportVerified
