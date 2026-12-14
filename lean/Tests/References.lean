import Examples.Store

open Cohesive Cohesive.Portable
open scoped Cohesive.ExpressionSyntax

-- The macro resolves to exactly the original IR, including the enum schema.
example : orderSummary = ({
    id := "orders/summary"
    revision := 1
    result := shape { id : text, status : enumeration OrderStatus }
    project := .cons (path% id) (.cons (path% status) .nil)
  } : IR.PointRead Order) := rfl

private def renamed := query Order "orders/renamed" 2 {
  select { state := entity.status, key := entity.id }
}

example : renamed.result = shape { state : enumeration OrderStatus, key : text } := rfl
example : renamed.eval [draft.initial] (Order.key draft.initial) =
    some (OrderStatus.member "draft", "", ()) := rfl

example : True := by
  fail_if_success
    let _ := query Order "bad" 1 { select { id := entity.missing } }
  fail_if_success
    let _ := query Order "bad" 1 { select { id := cmd.id } }
  fail_if_success
    let _ := query Order "bad" 1 { select { id := entity.status.id } }
  fail_if_success
    let _ := query Order "bad" 1 { select { id := entity.id, id := entity.status } }
  fail_if_success
    let _ := query Order "bad" 0 { select { id := entity.id } }
  trivial

open scoped Cohesive.TransitionSyntax

-- The declaration captures the source automatically and the decision is a
-- member of the same enum used by the endpoint, before any HTTP interpretation.
#guard submit.source.startsWith "Store.lean:"
example : (submit.action.decide draft.initial ()).toOption.map (·.outcome) =
    some (SubmissionResult.member "submitted") := rfl

private def notified := transition Order "orders/notify" 1 {
  emits (shape { id : text })
  returns SubmissionResult
  require entity.status == .draft else .notDraft
  emit { id := entity.id }
  return .submitted
}

example : (notified.action.decide draft.initial ()).toOption.map (·.emissions) =
    some [("", ())] := rfl

example : True := by
  fail_if_success
    let _ := transition Order "bad" 1 { returns SubmissionResult return .unknown }
  fail_if_success
    let _ := transition Order "bad" 1 { returns SubmissionResult return "Submitted" }
  fail_if_success
    let _ := transition Order "bad" 1 {
      returns SubmissionResult
      require entity.status == .draft else .unknown
      return .submitted
    }
  fail_if_success
    let _ : Endpoint := .post "submit" "/orders/{id}/submit" submit
  fail_if_success
    let _ : Endpoint := .post "submit" "/orders/{id}/submit" submit (respond { submitted => 200 })
  fail_if_success
    let _ : Endpoint := .post "submit" "/orders/{id}/submit" submit
      (respond { reserved => 200, insufficient => 409 })
  trivial

-- Reject invalid kinds, untyped targets, unrelated result enums and key paths
-- at elaboration time, before the linker has a catalog to examine.
example (_next : Workflow.Body FulfillmentRequest FulfillmentResult) : True := by
  fail_if_success
    let _ := Endpoint.get "submit" "/submit/{id}" submit
  fail_if_success
    let _ := Endpoint.post "order" "/orders/{id}" orderSummary
  fail_if_success
    let _ := Endpoint.jsonLines "run" ("store/fulfill", 1)
  fail_if_success
    let _ : Workflow.Body FulfillmentRequest FulfillmentResult :=
      .existsRow submit (path% order) _next _next
  fail_if_success
    let _ : Workflow.Body FulfillmentRequest FulfillmentResult :=
      .call reserve (path% sku) () _next _next
  fail_if_success
    let _ : Workflow.Body FulfillmentRequest FulfillmentResult :=
      .call submit (path% missing) () _next _next
  fail_if_success
    let _ : Workflow.Body FulfillmentRequest FulfillmentResult :=
      .done (CheckResult.member "unknown")
  trivial

private def diagnostic (app : Application) : String :=
  match app.checkLinks with
  | .ok _ => ""
  | .error reason => reason

#guard diagnostic store == ""
#guard diagnostic { store with workflows := [check] } == "unresolved target 'store/fulfill'"
#guard diagnostic { store with workflows := [check, fulfill, fulfill] } ==
  "duplicate operation 'store/fulfill'"

#guard (diagnostic { store with endpoints := [
    .post "submit" "/submit/{id}" submit (respond { submitted => 204, notDraft => 409 })]
  }).contains "invalid HTTP status"

-- A record update must not redirect the public binding or a private step.
private def changed : Operation Order :=
  { submit with action := transition { return .submitted } }

#guard diagnostic { store with endpoints := [
    .post "submit" "/submit/{id}" changed (respond { submitted => 200, notDraft => 409 })] } ==
  "conflicting definition for 'orders/submit@1'"
#guard diagnostic { store with entities := [{ orders with transitions := [changed] }, stock] } ==
  "conflicting definition for 'orders/submit@1'"

-- Different projections, initializers and even kinds can reuse a name in
-- independent Lean declarations. Linking must reject all three aliases.
private def partialOrder : IR.PointRead Order where
  id := orderSummary.id
  revision := orderSummary.revision
  result := shape { id : text }
  project := .cons (path% id) .nil

private def submitted : IR.Create Order :=
  { draft with initial := ("", "local", OrderStatus.member "submitted", ()) }

private def impostor : Operation Order :=
  { submit with id := orderSummary.id }

#guard diagnostic { store with endpoints := [.get "order" "/orders/{id}" partialOrder] } ==
  "conflicting definition for 'orders/summary@1'"
#guard diagnostic { store with endpoints := [.post "create" "/orders" submitted] } ==
  "conflicting definition for 'orders/create@1'"
#guard diagnostic { store with endpoints := [.jsonLines "lookup" impostor] } ==
  "conflicting definition for 'orders/summary@1'"

private def other : Workflow CheckRequest CheckResult :=
  { check with
    body := .existsRow stockSummary (path% sku)
      (.done (CheckResult.member "unknown")) (.done (CheckResult.member "present")) }

#guard diagnostic { store with endpoints := [.jsonLines "check" other] } ==
  "conflicting definition for 'store/check@1'"

private def unused : Workflow FulfillmentRequest CheckResult :=
  { id := check.id, revision := check.revision
    body := .existsRow stockSummary (path% sku)
      (.done (CheckResult.member "present")) (.done (CheckResult.member "unknown")) }

private def incomplete : Workflow CheckRequest CheckResult :=
  { check with
    body := .existsRow stockSummary (path% sku)
      (.done (CheckResult.member "present")) (.done (CheckResult.member "present")) }

#guard (diagnostic { store with workflows := [unused] }).contains "workflow inputs"
#guard (diagnostic { store with workflows := [incomplete] }).contains "workflow result"
