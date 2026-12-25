import Cohesive.Portable
import Examples.Shared.LocalInfra

/-! The review fixture mirrors ScopedEventHandlerTests.cs. -/
open Cohesive Cohesive.Portable Cohesive.Portable.IR.Process
open scoped Cohesive.WorkflowSyntax Cohesive.ExpressionSyntax
namespace ReviewScope

def Input := shape {
  first : integer, second : integer, review : integer, deadline : integer,
  cleanup : integer, indexAt : integer }
def Notice := shape { document : text, ready : flag }
def Result := enum "review/result" 1 { closed => "Closed" }
def update : Ref := ⟨"review/update", 1⟩
def withdraw : Ref := ⟨"review/withdraw", 1⟩

open Workflow.Script in
def review : Workflow Input Result :=
  workflow "review" 1 fun input => do
    eventScope ("review", sleepUntil input.review) [
      ("reminder", .nonInterrupting, do
        Workflow.Script.awaitMatch {retentionMs := 60000}
          [Workflow.Script.onTimer "first" 0 (path% first) (pure ())]
        Workflow.Script.awaitMatch {retentionMs := 60000}
          [Workflow.Script.onTimer "second" 0 (path% second) (pure ())]),
      ("deadline", .interrupting, Workflow.Script.awaitMatch {retentionMs := 60000}
        [Workflow.Script.onTimer "deadline" 0 (path% deadline) (pure ())]),
      ("withdraw", .interrupting, Workflow.Script.awaitMatch {retentionMs := 60000}
        [Workflow.Script.onSignal "withdraw" 1 withdraw Notice (fun _ => sleepUntil input.cleanup)]),
      ("update", .nonInterrupting, Workflow.Script.awaitMatch {retentionMs := 60000}
        [Workflow.Script.onSignal "update" 1 update Notice (fun _ => sleepUntil input.indexAt) (.payload (path% ready))])]
    return .closed

def durable := {review with durability := .required}
#guard !review.checkStandalone.isOk

open Cohesive.Infra Benchmark in
#guard
  let gaps := (realize {service with workflows := [durable]} localInfra).diagnostics
  let target := ⟨durable.id, durable.revision⟩
  gaps.contains (.scopedHandlersUnavailable target) &&
    gaps.contains (.workflowDurabilityUnavailable target)

private def scenario (winner : String) : Except String Bool := do
  let doc ← durable.lowerStandalone
  let initial ← EventScope.start doc "attempt/1" (fun p => match p.fields with
      | ["first"] => pure 1 | ["second"] => pure 2 | ["review"] => pure 5
      | ["deadline"] => pure (if winner == "deadline" then 5 else 10)
      | ["cleanup"] => pure 6 | ["indexAt"] => pure 7
      | _ => throw "unknown deadline")
  let delivery (name : String) (contract : Ref) : Except String EventScope.Delivery := do
    let some label := initial.live.lookup name | throw "missing subscription"
    return {attempt := initial.attempt, branch := name, label, contract, emission := name,
            payload := Lean.Json.mkObj [("document", .str "v1"), ("ready", .bool true)]}
  let step (s : EventScope.State) (minute : Int) (messages : List EventScope.Delivery := []) := do
    let restored ← Lean.fromJson? (Lean.toJson s)
    EventScope.advance doc restored minute messages
  let one ← step initial 1 []
  let two ← step one 2 []
  unless two.trace == [("reminder", "first"), ("reminder", "second")] do throw "reminders"
  let msg ← delivery "update" update
  let stale ← step two 3 [{msg with attempt := "attempt/0"}]
  unless stale == two do throw "stale attempt advanced"
  if (step stale 3 [{msg with payload := Lean.Json.mkObj [("ready", .bool false)]}]).isOk then
    throw "guard accepted disabled update"
  let cancelled ← EventScope.cancel doc stale
  unless (← step cancelled 3 [msg]) == cancelled && cancelled.cancelled do throw "parent cancellation"
  let other := {msg with emission := "z"}
  let active ← step stale 3 [other, msg]
  unless (← EventScope.receipt active msg) == some .consumed &&
      (← EventScope.receipt active other) == some .superseded do throw "receipt arbitration"
  if (step active 2 []).isOk then throw "regressing clock"
  let duplicate ← step active 4 [msg]
  unless active.trace == duplicate.trace && active.receipts == duplicate.receipts do throw "duplicate"
  let stop ← delivery "withdraw" withdraw
  if (step duplicate 4 [{stop with emission := msg.emission}]).isOk then throw "reused emission"
  -- A due deadline outranks withdrawal by ordinal branch identity.
  let closing ← step duplicate 5 (if winner == "review" then [] else [stop])
  unless closing.live.map Prod.fst == (match winner with
    | "withdraw" => ["withdraw"] | "review" => ["update"] | _ => []) do throw "wrong drain"
  let done ← step closing 7 []
  let late ← step done 8 [{msg with emission := "late"}]
  return late.winner == some winner && late.live.isEmpty && late == done

#guard (scenario "review").toOption == some true
#guard (scenario "withdraw").toOption == some true
#guard (scenario "deadline").toOption == some true
end ReviewScope

namespace ReviewScope.Owned
open Workflow.Script Cohesive.Infra Benchmark

def Params := shape { due : integer }
-- The exemption from the serial timer rule requires a scope owner.
private def unowned : Workflow Params Result := workflow "review/unowned" 1 fun input => do
  Workflow.Script.awaitMatch {retentionMs := 60000}
    [onSignal "update" 1 update Notice (fun _ => pure ())]
  sleepUntil input.due
  return .closed

#guard match ({unowned with durability := .required}).checkStandalone with
  | .error reason => reason.contains "require a timer"
  | _ => false

def child : Workflow Params Result := workflow "review/index" 1 fun input => do
  sleepUntil input.due
  return .closed

def protocol : ChildProtocol Params Result := {
  child := {child with durability := .required}, contract := ⟨"review/index", 1⟩
  mapping := ⟨"done", "fault", "cancelled", "expired"⟩ }

def parent : Workflow Params Result := workflow "review/owned" 1 fun input => do
  checkpoint
  eventScope ("review", sleepUntil input.due) [
    ("withdraw", .interrupting, Workflow.Script.awaitMatch {retentionMs := 60000}
      [onSignal "withdraw" 1 withdraw Notice (fun _ => pure ())]),
    ("update", .nonInterrupting, Workflow.Script.awaitMatch {retentionMs := 60000}
      [onSignal "update" 1 update Notice (fun _ =>
        invokeOwned protocol [("due", .expr (.field (k := .integer) {fields := ["due"]}))] 60000
          (fun _ => pure ()) (fun _ => pure ()) (pure ()) (pure ()))])]
  return .closed

def owner := {parent with durability := .required}
def app : Application := {service with
  workflows := [protocol.child, owner]
  apis := [{name := "reviews", endpoints := [.jsonLines "review" owner]}]}

private def checkOwnership : Except String Bool := do
  let some doc := (← app.lower).workflows.find? (·.target.id == owner.id) | throw "missing owner"
  let .effect (.durableCut next) := doc.definition.entry | throw "missing initial checkpoint"
  let s ← EventScope.start doc "attempt" (fun _ => pure 5) (some next.target)
  let send (branch : String) (contract : Ref) : Except String EventScope.Delivery := do
    let some label := s.live.lookup branch | throw "missing subscription"
    return {attempt := s.attempt, branch, label, contract, emission := branch}
  let active ← EventScope.advance doc s 2 [← send "update" update]
  let [label] := EventScope.children doc active | throw "expected indexing child"
  let restored ← Lean.fromJson? (Lean.toJson active)
  let stop ← EventScope.advance doc restored 5 [← send "withdraw" withdraw]
  let cancelled ← EventScope.cancel doc restored
  unless stop.winner == some "withdraw" && stop.live.isEmpty &&
      stop.cancellationRequests == [label] && cancelled.cancellationRequests == [label] do
    throw "missing cancellation request"
  let draining ← EventScope.advance doc restored 5
  unless draining.winner == some "review" && EventScope.children doc draining == [label] do
    throw "lost child while draining"
  let settled ← EventScope.advance doc draining 6 [] [⟨s.attempt, label, "done"⟩]
  return settled.live.isEmpty && settled.childExits.length == 1 && settled.cancellationRequests.isEmpty

#guard checkOwnership.toOption == some true
#guard match (realize app {localInfra with processes := .postgres database, admission := {capacity := 100}}).checkLinks with
  | .error reason => reason.contains "child invocation inside event scopes"
  | _ => false
end ReviewScope.Owned
