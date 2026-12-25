import Examples.Remainder
import Examples.Shared.Saga
import Examples.Shared.Shipping

/-! Workflow diagnostics must survive reference execution, linking and deployment
checks. None of these tests needs a solver, scheduler or live repository. -/
namespace WorkflowDiagnostics
open Cohesive Cohesive.Portable
open scoped Cohesive.WorkflowSyntax

/-- error: [workflow.signature] Declare the input and result with ': Workflow Input Outcome' or use the inline 'input ... returns ...' form. -/
#guard_msgs in
private def unresolved := Workflow.atomic .readCommitted <|
  workflow "test/unknown" 1 fun order => do
    require exists Remainder.summary(order.orderId) else .missing
    return .found

/-- error: [workflow.field] In 'parcel.badId', unknown field 'badId' -/
#guard_msgs in
private def missingKey : Workflow Benchmark.Key Remainder.Lookup :=
  workflow "test/key" 1 fun parcel => do
    require exists Remainder.summary(parcel.badId) else .missing
    return .found

/-- error: [workflow.field] In 'line.quantity', field 'quantity' has type integer, expected text -/
#guard_msgs in
private def wrongKey : Workflow Benchmark.Key Remainder.Outcome :=
  workflow "test/row" 1 fun order => do
    let rows ← fetch Remainder.reservations {orderId := order.orderId}
    let line ← require one rows else .conflict
    require exists Remainder.summary(line.quantity) else .missing
    return .ok

private def interrupted : Workflow Benchmark.Key Remainder.Lookup :=
  Workflow.atomic .readCommitted <|
    workflow "test/suspend" 3 fun order => do
      require exists Remainder.summary(order.orderId) else .missing
      checkpoint
      return .found

private def failure : Except String Unit → Option String
  | .error msg => some msg
  | .ok _ => none

private def issue (w : Workflow i r) (rule : String) (path : List String) : Bool :=
  match w.validateScopes with
  | .ok _ => false
  | .error d =>
    d.workflow == ⟨w.id, w.revision⟩ && d.source == w.source &&
    d.path == path && d.code == "processes.compilation.atomicScope." ++ rule &&
    !d.message.isEmpty && failure w.checkScopes == some (toString d)

#guard !interrupted.source.isEmpty
#guard issue interrupted "crossesDurableBoundary" ["body", "accepted", "checkpoint"]
#guard failure (interrupted.preflight ("A", ())) == failure interrupted.checkScopes
#guard failure interrupted.checkStandalone == failure interrupted.checkScopes
#guard failure ({Remainder.service with workflows := [interrupted]} : Application).checkLinks == failure interrupted.checkScopes
#guard issue (Workflow.atomic .snapshot Shipping.ship) "containsExternalInteraction" ["body", "effect"]
#guard issue (Workflow.atomic .snapshot Benchmark.sagaFulfill) "nested" ["body", "accepted", "accepted", "then", "saga"]
#guard issue {Benchmark.sagaFulfill with durability := .optional} "sagaDurability" ["durability"]
#guard issue {Remainder.lookupBalance with durability := .required} "wholeAttemptDurability" ["durability"]

private def afterOne : Workflow Benchmark.Key Remainder.Outcome :=
  Workflow.atomic .readCommitted <|
    workflow "test/capture" 2 fun order => do
      let rows ← fetch Remainder.reservations {orderId := order.orderId}
      let line ← require one rows else .conflict
      let more ← fetch Remainder.reservations {orderId := order.orderId}
      require nonempty more else .missing
      return .ok

#guard issue afterOne "capture" ["body", "next", "one", "rows"]
#guard Remainder.cancelRemainder.validateScopes.isOk
#guard Benchmark.sagaFulfill.validateScopes.isOk
#guard Shipping.ship.validateScopes.isOk

private def incomplete : Workflow Benchmark.Key Remainder.Lookup :=
  workflow "test/coverage" 2 fun _ => do
    return .found

#guard failure incomplete.checkStandalone == some
  s!"{incomplete.source} test/coverage@2 [workflow.inputs] inputs mismatch, unused [orderId]"

private def launched : Workflow Benchmark.Key Remainder.Lookup :=
  workflow "test/outcomes" 2 fun order => do
    require order.orderId == "" else .found
    return .found
#guard failure launched.checkStandalone == some
  s!"{launched.source} test/outcomes@2 [workflow.outcomes] outcomes mismatch, unused [missing]"

-- Do not reject a signature which a later argument can determine.
private def sameContract (w : Workflow i r) (_ : Workflow i r) := w
private def checked := sameContract
  (workflow "test/inferred" 1 fun order => do
    require exists Remainder.summary(order.orderId) else .missing
    return .found)
  Remainder.lookupBalance

#guard checked.checkScopes.isOk

private def nested : Workflow Benchmark.Key Remainder.Lookup :=
  workflow "test/nested" 1 fun order => do
    atomic .snapshot do
      atomic .snapshot do
        require exists Remainder.summary(order.orderId) else abort .missing
    return .found

#guard issue nested "nested" ["body", "atomic", "atomic"]
#guard issue {nested with body := .rollback (Remainder.Lookup.member "missing") nested.body}
  "orphanRollback" ["body", "rollback"]

private def decline : Workflow Benchmark.Request Benchmark.Outcome :=
  workflow "test/decline" 1 fun input => do
    saga do
      atomic .snapshot do
        require call Benchmark.takeStock(input.sku) {quantity := input.quantity} else abort .insufficient
      compensate do
        require call Benchmark.putBack(input.sku) {quantity := input.quantity} else .failed
      return .reserved

#guard issue decline "participantDecline" ["body", "saga", "compensate", "decline"]
#guard issue {Benchmark.sagaFulfill with recovery := .restartAttempt} "recovery" ["recovery"]

-- A suspension in the rejection arm must not be reported on the happy path.
private def refused : Workflow Benchmark.Key Remainder.Lookup :=
  Workflow.atomic .readCommitted <|
    workflow "test/refusal" 1 fun order => do
      require exists Remainder.summary(order.orderId) else do
        checkpoint
        return .missing
      return .found

#guard issue refused "crossesDurableBoundary" ["body", "declined", "checkpoint"]
#guard failure ({Remainder.deployment with application :=
    {Remainder.service with workflows := [refused]}} : Cohesive.Infra.Deployment).checkLinks ==
  failure refused.checkScopes

-- Admission can fail even for a well-formed workflow. Keep the portable gap
-- and identify the offending transaction without changing its isolation.
private def fixed : Cohesive.Infra.Deployment :=
  {Remainder.deployment with application :=
    {Remainder.service with workflows := [Workflow.atomic .snapshot Remainder.lookupBalance]}}

#guard fixed.diagnostics == [.snapshotBeforeSubjectLock]
#guard (failure fixed.checkLinks).any fun msg =>
  msg.contains "orders/lookup@1" && msg.contains "snapshotBeforeSubjectLock" &&
  msg.contains ".readCommitted"

private def importSnapshot : Cohesive.Infra.Deployment :=
  let infra := Remainder.deployment.infrastructure
  {Remainder.deployment with infrastructure := {infra with
    imports := infra.imports.map fun m => {m with scope? := some ⟨.batch 1, .serializable⟩}}}
#guard (failure importSnapshot.checkLinks).any fun msg =>
  msg.contains "import 'orders'" && msg.contains "serializable"
#guard Remainder.deployment.checkLinks.isOk

-- Read the reported range back from this fixture. This checks the exact
-- text (including Unicode and indentation) without pinning test line numbers.
private def excerpt (file : Lean.FileMap) (s : Workflow.Span) : String :=
  let a := file.ofPosition ⟨s.startLine, s.startColumn - 1⟩
  let b := file.ofPosition ⟨s.endLine, s.endColumn - 1⟩
  String.Pos.Raw.extract file.source a b

private def statement (file : Lean.FileMap) (w : Workflow i r) : Option String := do
  let .error d := w.validateScopes | none
  let s ← d.span?
  guard (s.file == "WorkflowDiagnostics.lean" && (toString d).startsWith (toString s ++ " "))
  return excerpt file s

private def graph : Workflow Benchmark.Key Remainder.Lookup :=
  Workflow.atomic .readCommitted <|
    workflow "test/graph" 1 fun _ => {
      effect (.durableCut { target := "done" })
      resume done { return .found }
    }

private def wrongArm : Workflow Benchmark.Key Remainder.Outcome :=
  Workflow.atomic .readCommitted <|
    workflow "test/cardinality" 1 fun order => do
      let rows ← fetch Remainder.reservations {orderId := order.orderId}
      let line ← require one rows else
        | .many => do
          checkpoint
          return .conflict
        | .empty => return .missing
      return .ok

private def rollback : Workflow Benchmark.Key Remainder.Lookup :=
  workflow "test/handler" 1 fun order => do
    atomic .readCommitted do
      require exists Remainder.summary(order.orderId) else abort .missing
    else reason => do
      atomic .readCommitted do
        checkpoint
      return reason
    return .found

private def loop : Workflow Benchmark.Key Remainder.Outcome :=
  Workflow.atomic .readCommitted <|
    workflow "test/loop" 1 fun order => do
      let rows ← fetch Remainder.reservations {orderId := order.orderId}
      for line in rows do
        require line.remaining == 0 else .conflict
      return .ok

private def lexical : Workflow Benchmark.Key Remainder.Lookup :=
  workflow "test/lexical" 1 fun order => do
    atomic .readCommitted do
      require exists Remainder.summary(order.orderId) else abort .missing
    atomic .snapshot do
      require exists Remainder.summary(order.orderId) else abort .missing
    return .found

private def queued : Workflow Remainder.Amount Remainder.Result :=
  workflow "test/queued" 1 fun input => do
    checkpoint
    require 1 <= input.quantity - 1 else .conflict
    return .applied

run_cmd do
  let file ← Lean.getFileMap
  unless statement file interrupted == some "checkpoint" &&
      statement file refused == some "checkpoint" &&
      statement file wrongArm == some "checkpoint" &&
      statement file rollback == some "checkpoint" &&
      statement file afterOne == some "let more ← fetch Remainder.reservations {orderId := order.orderId}" &&
      statement file nested == some "atomic .snapshot do\n        require exists Remainder.summary(order.orderId) else abort .missing" &&
      statement file decline == some "require call Benchmark.putBack(input.sku) {quantity := input.quantity} else .failed" &&
      statement file graph == some "effect (.durableCut { target := \"done\" })" do
    throwError "expected the failing statement in each scope diagnostic"
  unless statement file loop == some "for line in rows do\n        require line.remaining == 0 else .conflict" do
    throwError "expected the loop, including its body"
  let [(_, _), (.snapshot, some block)] := lexical.isolationSites
    | throwError "expected a location for the second transaction"
  let deploy := {fixed with application := {Remainder.service with workflows := [lexical]}}
  unless excerpt file block == "atomic .snapshot do\n      require exists Remainder.summary(order.orderId) else abort .missing" &&
      (failure deploy.checkLinks).any (·.contains (toString block)) do
    throwError "expected the transaction responsible for the deployment mismatch"
  let [(label, _)] := queued.continuations | throwError "expected one resumption"
  let some missing := interrupted.sites.span? | throwError "missing read span"
  -- Standalone linking has no catalog. The unresolved read should name its
  -- own statement even though its normal continuation has a checkpoint.
  let free := {interrupted with atomicIsolation? := none}
  unless (failure free.checkStandalone).any fun msg =>
      msg.startsWith (toString missing) && msg.contains "unresolved target" do
    throwError "expected the read responsible for the missing dependency"
  let some span := (queued.continuationSites.get? label).bind (·.span?)
    | throwError "missing checkpoint resumption"
  unless excerpt file span == "require 1 <= input.quantity - 1 else .conflict" &&
      (failure queued.checkStandalone).any (·.startsWith (toString span)) do
    throwError "the arithmetic diagnostic must use the resumed guard"

#guard issue wrongArm "crossesDurableBoundary" ["body", "next", "many", "checkpoint"]
#guard issue rollback "crossesDurableBoundary" ["body", "atomic", "declined", "rollback", "atomic", "checkpoint"]

-- Unlocated bodies and policy errors keep declaration-level diagnostics.
private def unlocated : Workflow Benchmark.Key Remainder.Lookup :=
  {interrupted with sites := .empty}

#guard match unlocated.validateScopes with
  | .error d => d.span?.isNone && (toString d).startsWith unlocated.source
  | _ => false
#guard match ({Benchmark.sagaFulfill with durability := .optional}).validateScopes with
  | .error d => d.span?.isNone
  | _ => false

-- Hold the existing declaration provenance fixed while moving every
-- statement. Check the exact portable representation, including labels.
private def shifted : Workflow Shipping.ShippingRequest Shipping.Result :=
  workflow "shipping/ship" 1 fun request => do

    let tracking ← request Shipping.shipment else fail .refused
    parallel all {
      notify := emit Shipping.started tracking,
      confirm := await Shipping.delivered until request.dueAt retainMs 86400000 else fail .expired
    }
    return .confirmed

private def wire (w : Workflow i r) :=
  (w.lowerStandalone.bind (·.toJsonPair)).toOption.map Lean.Json.compress

#guard shifted.sites.span? != Shipping.ship.sites.span?
#guard (wire Shipping.ship).isSome &&
  wire {shifted with source := Shipping.ship.source} == wire Shipping.ship

end WorkflowDiagnostics
