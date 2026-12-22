import Examples.Shared.LocalInfra

/-! Relay a typed record between two durable workflows using an exact wait registration. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace Routed
def Input := shape { opensAt : integer, dueAt : integer, eligible : flag }
def Result := enum "approval/result" 1 { approved => "Approved", expired => "Expired" }
def confirmed : IR.Process.Ref := ⟨"approval/confirmed", 1⟩

def Notice := shape { valid : flag, approved : flag }
open Workflow.Script

def process : Workflow Input Result :=
  workflowOf "approval/window" 2 location% do
    awaitMatch {retentionMs := 60000} [
      onSignal "approve" 5 confirmed Notice (fun notice => do
        Workflow.Script.requireBound (notice.select (path% approved)) (Result.member "expired")
        return Result.member "approved")
        (.payload (path% valid)),
      onSignal "deny" 5 ⟨"approval/denied", 1⟩ Notice (fun _ => pure (Result.member "expired"))
        (.input (path% eligible)),
      onTimer "close" 6 (path% dueAt) (pure (Result.member "expired")),
      onTimer "review" 2 (path% opensAt) (pure (Result.member "expired"))]

def durable := { process with durability := .required }
def RelayInput := shape { destination : text, dueAt : integer }
def relay : Workflow RelayInput Result :=
  workflowOf "approval/relay" 1 location% do
    awaitMatch {retentionMs := 60000} [
      onSignal "forward" 5 ⟨"approval/forward", 1⟩ Notice (fun notice => do
        sendSignal confirmed (path% destination) notice
        return Result.member "approved"),
      onTimer "close" 6 (path% dueAt) (pure (Result.member "expired"))]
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
end Routed

def main : IO Unit := Routed.deployment.exportVerified
