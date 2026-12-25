import Examples.Shared.LocalInfra

/-! A caller can use the same bounded request with a provider or an open workflow port. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax
open Workflow.Script

namespace Exchange
def Order := shape { destination : text, units : integer }
def Reservation := shape { quantity : integer }
def Window := shape { dueAt : integer }
def Result := enum "reservation/result" 1 {
  reserved => "Reserved", short => "Short", refused => "Refused", expired => "Expired" }

def accepted : ReplyCase := { contract := ⟨"stock/accepted", 1⟩, outcome := "accepted", row := Reservation }
def shortage : ReplyCase := { contract := ⟨"stock/short", 1⟩, outcome := "short", row := Reservation }
def denied : ReplyCase := { contract := ⟨"stock/denied", 1⟩, outcome := "denied", row := Reservation }
def reserve : Workflow.Script.Protocol := {
  contract := ⟨"stock/reserve", 1⟩, row := Reservation, responses := [accepted, shortage, denied] }

def receiver : Workflow Window Result :=
  workflow "stock/service" 1 fun window => do
    awaitMatch retainMs 60000 {
      onRequest "reserve" reserve as req reply ticket
          priority 1 => do
        ifBound req.quantity <= 0 then do
          ticket.reply denied req
          return .refused
        else do
          ifBound req.quantity <= 10 then do
            ticket.reply accepted req
            return .reserved
          else do
            ticket.reply shortage req
            return .short
      onTimer "close" window.dueAt priority 2 => do
        return .expired
    }

def caller : Workflow Order Result :=
  workflow "stock/caller" 1 fun order => do
    request reserve to order.destination { quantity := order.units + 1 } withinMs 60000 {
      onOutcome accepted as confirmation => do
        requireBound confirmation.quantity == order.units + 1 else .refused
        return .reserved
      onOutcome shortage => do
        return .short
      onOutcome denied => do
        return .refused
      onTimeout => do
        return .expired
    }

def ExternalOrder := shape { units : integer }

def externalCall : Workflow ExternalOrder Result :=
  workflow "stock/external" 1 fun order => do
    request reserve { quantity := order.units + 1 } withinMs 60000 {
      onOutcome denied => do
        return .refused
      onOutcome accepted as confirmation => do
        requireBound confirmation.quantity == order.units + 1 else .refused
        return .reserved
      onOutcome shortage => do
        return .short
      onTimeout => do
        return .expired
    }

-- Dropping a terminal outcome or replacing it with a duplicate is invalid.
example : Workflow ExternalOrder Result := by
  fail_if_success
    exact workflow "stock/incomplete" 1 fun order => do
      request reserve { quantity := order.units } withinMs 500 {
        onOutcome accepted => do return .reserved
        onOutcome denied => do return .refused
        onTimeout => do return .expired
      }
  fail_if_success
    exact workflow "stock/duplicate" 1 fun order => do
      request reserve { quantity := order.units } withinMs 500 {
        onOutcome accepted => do return .reserved
        onOutcome denied => do return .refused
        onOutcome denied => do return .short
        onTimeout => do return .expired
      }
  exact externalCall

def client := { caller with durability := .required }
def provider := { receiver with durability := .required }
def remote := { externalCall with durability := .required }
def api : Api where
  name := "stock"
  endpoints := [.jsonLines "caller" client, .jsonLines "receiver" provider, .jsonLines "external" remote]
def app : Application := { service with
  id := "stock/exchange", revision := 1, workflows := [client, provider, remote], apis := [api] }
def deployment := realize app { localInfra with
  id := "stock/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
open InteractionGraph

-- Both directions expose compatible message ports under their exact contracts.
private def connected : Except String Unit := do
  let graph ← app.interactions
  let some origin := graph.computation? (.workflow client) | throw "missing caller"
  let some target := graph.computation? (.workflow provider) | throw "missing receiver"
  let boundary := Boundary.message (.request reserve.contract)
  let some source := origin.outputs.find? (·.boundary == boundary) | throw "missing request"
  let some sink := target.inputs.find? (·.boundary == boundary) | throw "missing request port"
  unless (source.connect sink).isOk do throw "incompatible request"
  for c in reserve.responses do
    let reply := Boundary.message (.reply c.contract)
    let some src := target.outputs.find? (·.boundary == reply) | throw "missing response"
    let some dst := origin.inputs.find? (·.boundary == reply) | throw "missing response port"
    unless (src.connect dst).isOk do throw "incompatible reply"

#guard connected.isOk

end Exchange

def main : IO Unit := Exchange.deployment.exportVerified
