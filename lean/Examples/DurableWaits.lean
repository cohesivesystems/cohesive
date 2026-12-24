import Examples.Shared.LocalInfra

/-! A fulfillment approval window. Signals apply to exactly one open registration. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace Approval
def Input := shape { opensAt : integer, dueAt : integer, eligible : flag }
def Result := enum "approval/result" 1 { approved => "Approved", expired => "Expired" }
def confirmed : IR.Process.Ref := ⟨"approval/confirmed", 1⟩

def process : Workflow Input Result :=
  workflow "approval/window" 1 fun input => do
    sleepUntil input.opensAt
    await confirmed when input.eligible until input.dueAt retainMs 60000 else fail .expired
    return .approved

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
end Approval

def main : IO Unit := Approval.deployment.exportVerified

-- Compare both guard values at the exact deadline and check the timeout edge.
private def verifyGuard : Except String Unit := do
  let some (.effect notice) := Approval.process.continuations.lookup "entry_next"
    | throw "missing approval wait"
  let deadline := fun _ => pure 100
  let observation := IR.Process.WaitObservation.delivered Approval.confirmed 100
  let some yes ← notice.resumeWait deadline none observation (fun _ => pure true)
    | throw "eligible confirmation lost the tie"
  unless (← notice.resumeWait deadline none observation (fun _ => pure false)).isNone do
    throw "disabled confirmation was accepted"
  let some no ← notice.resumeWait deadline none (.clock 101) (fun _ => pure false)
    | throw "disabled confirmation lost its timeout"
  if yes.target == no.target then throw "ambiguous outcome"

#guard verifyGuard.isOk
