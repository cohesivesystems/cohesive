import Examples.Shared.LocalInfra

/-! Relay a typed record between two durable workflows using an exact wait registration. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace Routed
def Input := shape { opensAt : integer, dueAt : integer, eligible : flag }
def Result := enum "approval/result" 1 { approved => "Approved", expired => "Expired" }
def confirmed : IR.Process.Ref := ⟨"approval/confirmed", 1⟩

def Notice := shape { valid : flag, approved : flag }

def denied : IR.Process.Ref := ⟨"approval/denied", 1⟩

def process : Workflow Input Result :=
  workflow "approval/window" 2 fun input => do
    awaitMatch retainMs 60000 {
      onSignal "approve" confirmed as notice : Notice priority 5 when notice.valid => do
        requireBound notice.approved else .expired
        return .approved
      onSignal "deny" denied as _notice : Notice priority 5 when input.eligible => do
        return .expired
      onTimer "close" input.dueAt priority 6 => do
        return .expired
      onTimer "review" input.opensAt priority 2 => do
        return .expired
    }

def durable := { process with durability := .required }
def RelayInput := shape { destination : text, dueAt : integer }
def forwardNotice : IR.Process.Ref := ⟨"approval/forward", 1⟩

def relay : Workflow RelayInput Result :=
  workflow "approval/relay" 1 fun input => do
    awaitMatch retainMs 60000 {
      onSignal "forward" forwardNotice as notice : Notice priority 5 => do
        sendSignal confirmed input.destination notice
        return .approved
      onTimer "close" input.dueAt priority 6 => do
        return .expired
    }

def sender := {relay with durability := .required}
def api : Api where
  name := "approvals"
  endpoints := [.jsonLines "approve" durable, .jsonLines "relay" sender]

def app : Application := { service with
  id := "approval/service", revision := 1, workflows := [durable, sender], apis := [api] }

def deployment := realize app { localInfra with
  id := "approval/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
open InteractionGraph

private def connected : Except String Unit := do
  let graph ← app.interactions
  let some origin := graph.computation? (.workflow sender) | throw "missing sender"
  let some target := graph.computation? (.workflow durable) | throw "missing receiver"
  let boundary := Boundary.message (.signal confirmed)
  let some source := origin.outputs.find? (·.boundary == boundary) | throw "missing source"
  let some sink := target.inputs.find? (·.boundary == boundary) | throw "missing sink"
  unless (source.connect sink).isOk do throw "incompatible signal ports"

#guard connected.isOk
-- A guard must select a known flag and the registration must be text.
example : True := by
  fail_if_success
    let _ : Workflow RelayInput Result := workflow "relay/field" 1 fun input => do
      awaitMatch retainMs 60000 {
        onSignal "forward" forwardNotice as notice : Notice priority 5 when notice.missing => do
          sendSignal confirmed input.destination notice
          return .approved
        onTimer "close" input.dueAt priority 6 => do
          return .expired
      }
  fail_if_success
    let _ : Workflow RelayInput Result := workflow "relay/guard" 1 fun input => do
      awaitMatch retainMs 60000 {
        onSignal "forward" forwardNotice as notice : Notice priority 5 when input.dueAt => do
          sendSignal confirmed input.destination notice
          return .approved
        onTimer "close" input.dueAt priority 6 => do
          return .expired
      }
  fail_if_success
    let _ : Workflow RelayInput Result := workflow "relay/address" 1 fun input => do
      awaitMatch retainMs 60000 {
        onSignal "forward" forwardNotice as notice : Notice priority 5 when notice.valid => do
          sendSignal confirmed input.dueAt notice
          return .approved
        onTimer "close" input.dueAt priority 6 => do
          return .expired
      }
  trivial
end Routed

def main : IO Unit := Routed.deployment.exportVerified
