import Examples.Shared.LocalInfra

/-! Select a matching quote, then guard a payment against its recorded terms. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax
open Workflow.Script

namespace Guarded
def Order := shape { orderId : text, openedAt : integer, windowMs : integer, fee : integer }
def Quote := shape { orderId : text, amount : integer, expiresAt : integer }
def Payment := shape { orderId : text, amount : integer }
def Result := enum "checkout/result" 1 { paid => "Paid", expired => "Expired" }

def offer : IR.Process.Ref := ⟨"checkout/quote", 1⟩
def accepted : ReplyCase := { contract := ⟨"checkout/accepted", 1⟩, outcome := "accepted", row := Payment }
def pay : Workflow.Script.Protocol := {
  contract := ⟨"checkout/pay", 1⟩, row := Payment, responses := [accepted] }

def checkout : Workflow Order Result :=
  workflow "checkout/window" 1 fun order => do
    awaitMatch retainMs 60000 {
      onSignal "quote" offer as quote : Quote priority 1
          when quote.orderId == order.orderId && 0 <= quote.amount => do
        awaitMatch retainMs 60000 {
          onRequest "pay" pay as payment reply ticket priority 1
              when payment.orderId == quote.orderId && payment.amount >= quote.amount + order.fee => do
            ticket.reply accepted payment
            return .paid
          onTimer "expiry" quote.expiresAt - 1000 priority 2 => do
            return .expired
        }
      onTimer "close" order.openedAt + order.windowMs priority 2 => do
        return .expired
    }

-- Guard predicates must return a flag. Timers cannot inspect a future payload.
example : Workflow Order Result := by
  fail_if_success
    exact workflow "bad/guard" 1 fun order => do
      awaitMatch retainMs 1000 {
        onSignal "quote" offer as quote : Quote priority 1 when quote.amount + order.fee => do
          return .paid
        onTimer "close" order.openedAt priority 2 => do return .expired
      }
  fail_if_success
    exact workflow "bad/timer" 1 fun order => do
      awaitMatch retainMs 1000 {
        onSignal "quote" offer as quote : Quote priority 1 => do return .paid
        onTimer "close" quote.expiresAt - order.fee priority 2 => do return .expired
      }
  fail_if_success
    exact workflow "bad/type" 1 fun order => do
      awaitMatch retainMs 1000 {
        onTimer "close" order.fee == 0 priority 2 => do return .expired
      }
  exact checkout

def durable := { checkout with durability := .required }
def api : Api where
  name := "checkout"
  endpoints := [.jsonLines "checkout" durable]
def app : Application := { service with
  id := "checkout/service", revision := 1, workflows := [durable], apis := [api] }
def deployment := realize app { localInfra with
  id := "checkout/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
#guard app.processModels.isOk
end Guarded

def main : IO Unit := Guarded.deployment.exportVerified
