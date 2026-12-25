import Examples.Store
import Examples.Shared.Queries

/-! Inspect the actual linked catalog, including private operations. All
checks run without a solver, host, serialization or generated clients. -/
open Cohesive Cohesive.Portable
open scoped Cohesive.TransitionSyntax
namespace PortableApplicationTests

private def inspect : Except String Bool := do
  let app ← store.lower
  let [orderModule, stockModule] := app.entities.toList | return false
  let [take, putBack] := stockModule.transitions.toList | return false
  let .atomicEntity := app.repository | return false
  let publicIds := app.endpoints.map (·.target.id)
  return app.target == ⟨store.id, store.revision⟩ && app.partition == store.partition &&
    orderModule.state.root.id == Order.id && stockModule.state.root.id == InventoryItem.id &&
    take.document.definition == (← reserve.lower).definition && take.requiresArithmetic &&
    take.enums.contains ReserveResult.id && !take.enums.contains ReleaseResult.id &&
    putBack.document.target == ⟨release.id, release.revision⟩ && !publicIds.contains release.id &&
    app.workflows.map (·.target.id) == #[check.id, fulfill.id, ready.id] &&
    (publicIds.filter (· == fulfill.id)).size == 2

#guard inspect.toOption == some true

private def routes (endpoints : List Endpoint) : Application :=
  { store with apis := [{ endpoints }] }

private def projected (ok conflict : Nat) : Endpoint :=
  .projected "submit" "/orders/{id}" submit
    ⟨[(SubmissionResult.member "submitted", ok), (SubmissionResult.member "notDraft", conflict)], rfl⟩ orderSummary

-- One path can serve distinct methods. The line-oriented method has its
-- own namespace and exposes the same command without an HTTP status table.
/-- Expose the same operation under independent protocol and reply contracts. -/
def protocols := routes [
  .get "order" "/orders/{id}" orderSummary,
  projected 200 409,
  .jsonLines "submit" submit,
  .post "direct" "/direct/{id}" submit (respond { submitted => 202, notDraft => 422 }),
  .decision "decision" "/{partition}/orders/{id}" submit
    (respond { submitted => 201, notDraft => 403 }) ]

private def inspectProtocols : Except String Bool := do
  let app ← protocols.lower
  let [.http read, .http write, .jsonLines "submit" (.command target ()), .http direct, .http full] :=
    app.endpoints.toList | return false
  let .command command row := write.operation | return false
  let .command _ standard := direct.operation | return false
  let .command _ decision := full.operation | return false
  return read.method == .get && write.method == .post && read.path == write.path &&
    read.operation == .read ⟨orderSummary.id, orderSummary.revision⟩ &&
    command == target && target == ⟨submit.id, submit.revision⟩ &&
    row.reply == .projected read.operation.target &&
    row.statuses.map (fun s => (s.outcome, s.code)) == [("submitted", 200), ("notDraft", 409)] &&
    standard.reply == .standard && standard.statuses.map (·.code) == [202, 422] &&
    full.segments == [.literal "", .partition, .literal "orders", .id] &&
    full.path == "/{partition}/orders/{id}" &&
    decision.reply == .decision && decision.statuses.map (·.code) == [201, 403]

#guard inspectProtocols.toOption == some true

/-- Catalog reads use a POST body even when there is no local entity module. -/
def queryOnly : Application :=
  { store with
    entities := [], workflows := [], queries := [Fulfillment.coverage]
    apis := [{ endpoints := [.query "coverage" "/coverage" Fulfillment.coverage] }] }

#guard (do
  let app ← queryOnly.lower
  let [.http route] := app.endpoints.toList | return false
  let [query] := app.queries.toList | return false
  return app.entities.isEmpty && route.method == .post &&
    route.operation == .catalog query.target : Except String Bool).toOption == some true

private def fails (reason : String) (app : Application) : Bool :=
  match app.lower with
  | .error e => e.contains reason
  | .ok _ => false

#guard fails "2xx success" (routes [projected 400 409])
#guard fails "4xx rejection" (routes [projected 200 201])
#guard fails "invalid HTTP status" (routes [projected 204 409])
#guard fails "ambiguous route" (routes [projected 200 409, .post "literal" "/orders/new" draft])
#guard fails "duplicate name" (routes [projected 200 409, .get "submit" "/read/{id}" orderSummary])
#guard fails "duplicate JSON Lines" (routes [.jsonLines "same" submit, .jsonLines "same" draft])
#guard fails "invalid HTTP binding" (routes [
  .decision "wrong" "/orders/{id}/{partition}" submit (respond { submitted => 200, notDraft => 409 })])
#guard fails "invalid HTTP binding" (routes [
  .decision "embedded" "/p{partition}/{partition}/orders/{id}" submit
    (respond { submitted => 200, notDraft => 409 })])
#guard fails "expected at least one transition" { store with entities := [{ orders with transitions := [] }] }

-- Every success path must be safe for a row projection, even when one of
-- the returns happens to share the name of a conventional rejection.
private def branched : Transition Order Shape.nil SubmissionResult :=
  { submit with action := transition {
    if entity.status == .draft then { return .submitted } else { return .notDraft }
  } }

#guard fails "2xx success" { store with
  workflows := [], entities := [{ orders with transitions := [.pack branched] }]
  apis := [{ endpoints := [.projected "submit" "/orders/{id}" branched
    (respond { submitted => 200, notDraft => 409 }) orderSummary] }] }

-- Identical enum names from independent modules must agree even if the
-- conflicting command is internal and no endpoint mentions the enum.
private def OtherResult := enum "orders/submission" 2 { other => "Other" }
private def other : Transition InventoryItem Shape.nil OtherResult :=
  transition "stock/other" 1 fun _ _ => do
    return .other

#guard fails "conflicting definitions for enum" { store with
  entities := [orders, { stock with transitions := [.pack reserve, .pack release, .pack other] }] }

example : True := by
  fail_if_success
    let _ : IR.Application.Status := ⟨"ok", 304, by decide⟩
  fail_if_success
    let _ : IR.Application.Endpoint := .jsonLines "submit"
      (.command ⟨submit.id, submit.revision⟩ (⟨.standard, []⟩ : IR.Application.HttpCommand))
  trivial

end PortableApplicationTests
