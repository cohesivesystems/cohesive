import Examples.Shared.LocalInfra

/-! A fulfillment approval window. Signals apply to exactly one open registration. -/
open Cohesive Cohesive.Portable Cohesive.Infra Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.WorkflowSyntax

namespace Selection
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
private def arbitration : Except String Unit := do
  let .effect (.awaitMatch [yes, no, close, _] _) := process.body | throw "missing wait"
  let eligible : List IR.Process.AwaitCandidate :=
    [⟨no, some "a"⟩, ⟨yes, some "z"⟩, ⟨yes, some "b"⟩]
  for order in [eligible, eligible.reverse] do
    unless (IR.Process.awaitWinner order).bind (·.emission) == some "b" do
      throw "wrong delivery"
    unless (IR.Process.awaitWinner (order ++ [⟨close, none⟩])).map (·.clause.id) == some "close" do
      throw "wrong deadline"

#guard arbitration.isOk
end Selection

def main : IO Unit := Selection.deployment.exportVerified
