import Examples.Shared.LocalInfra

/-! The winning check receives one typed reply, including on the refusal path. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace Inbound
def Input := shape { dueAt : integer, eligible : flag }
def Result := enum "approval/result" 1 { approved => "Approved", expired => "Expired" }
def confirmed : IR.Process.Ref := ⟨"approval/check", 1⟩

def Notice := shape { approved : flag }
open Workflow.Script

def accepted : ReplyCase := {contract := ⟨"approval/accepted", 1⟩, outcome := "accepted", row := Notice}
def refused : ReplyCase := {contract := ⟨"approval/refused", 1⟩, outcome := "refused", row := Notice}

def process : Workflow Input Result :=
  workflowOf "approval/window" 3 location% do
    awaitMatch {retentionMs := 60000} [
      onRequest "check" 5 confirmed Notice [accepted, refused] (fun notice ticket => do
        let yes ← decideBound (notice.select (path% approved))
        if yes then
          replyWith ticket accepted notice
          return Result.member "approved"
        else
          replyWith ticket refused notice
          Workflow.Script.abort (Result.member "expired")) (.input (path% eligible)),
      onTimer "close" 6 (path% dueAt) (pure (Result.member "expired"))]

def durable := { process with durability := .required }
def api : Api where
  name := "approvals"
  endpoints := [.jsonLines "approve" durable]

def app : Application := { service with
  id := "approval/service", revision := 1, workflows := [durable], apis := [api] }

def deployment := realize app { localInfra with
  id := "approval/deployment"
  processes := .postgres database
  admission := { capacity := 100 } }

#guard deployment.diagnostics.isEmpty
-- An obligation can be discharged on distinct, mutually exclusive branches.
-- Skipping either exit or using the same ticket twice is a link error.
private inductive Fault where
  | skipSuccess | skipFailure | duplicate
  deriving BEq

private def invalid (fault : Fault) : String :=
  let bad : Workflow Input Result := workflowOf "approval/window" 3 location% do
    awaitMatch {retentionMs := 60000} [
      onRequest "check" 5 confirmed Notice [accepted, refused] (fun notice ticket => do
        let yes ← decideBound (notice.select (path% approved))
        if yes then
          unless fault == .skipSuccess do
            replyWith ticket accepted notice
            if fault == .duplicate then replyWith ticket accepted notice
          return Result.member "approved"
        else
          unless fault == .skipFailure do replyWith ticket refused notice
          Workflow.Script.abort (Result.member "expired")) (.input (path% eligible)),
      onTimer "close" 6 (path% dueAt) (pure (Result.member "expired"))]
  let candidate : Workflow Input Result := {bad with durability := .required}
  match ({app with workflows := [candidate], apis := [{api with endpoints := [.jsonLines "approve" candidate]}]} :
    Application).checkLinks with
  | .error reason => reason
  | .ok _ => "accepted"

#guard invalid .skipSuccess == "exit with undischarged reply obligation"
#guard invalid .skipFailure == "exit with undischarged reply obligation"
#guard invalid .duplicate == "unavailable or discharged reply obligation"
private def replyPorts : Except String Unit := do
  let graph ← app.interactions
  let some receiver := graph.computation? (.workflow durable) | throw "missing workflow"
  unless receiver.inputs.any (fun p => p.boundary == .message (.request confirmed) &&
      p.payload == some (.object Notice)) do throw "missing typed request"
  for response in [accepted, refused] do
    unless receiver.outputs.any (fun p => p.boundary == .message (.reply response.contract) &&
        p.payload == some (.object Notice)) do throw "missing typed reply"

#guard replyPorts.isOk
end Inbound

def main : IO Unit := Inbound.deployment.exportVerified
