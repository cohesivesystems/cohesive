import Examples.Store

open Cohesive Cohesive.Portable
open scoped Cohesive.ExpressionSyntax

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

-- A record update must not redirect the public binding or a private step.
private def changed : Operation Order :=
  { submit with responses := [("OrderNotDraft", 409), ("Submitted", 201)] }

#guard diagnostic { store with endpoints := [.post "submit" "/submit/{id}" changed] } ==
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
