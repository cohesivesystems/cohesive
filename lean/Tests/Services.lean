import Examples.Shared.Services

/-! Reconcile explicit service membership with the existing method-first API.
Unreachable operations are checked too. Emit a live transactional deployment. -/
open Cohesive Cohesive.Portable
open FulfillmentServices

private def offered (ops : List Service.Operation) : Application :=
  { application with service? := some { FulfillmentServices.orders with operations := ops } }

private def members := FulfillmentServices.orders.operations

private def exposes (e : Endpoint) :=
  ({ application with apis := [{ endpoints := [e] }] } : Application).checkLinks.isOk

#guard application.checkLinks.isOk
#guard shipping.checkLinks.isOk
#guard !({ application with service? := none } : Application).checkLinks.isOk
#guard !({ application with service? := some { FulfillmentServices.orders with revision := 0 } }
  : Application).checkLinks.isOk
#guard !({ application with service? := some { FulfillmentServices.orders with id := "  " } }
  : Application).checkLinks.isOk
#guard !((offered []).checkLinks.isOk)
#guard !((offered (.invoke "getOrder" stockSummary :: members)).checkLinks.isOk)
#guard !((offered (.invoke "alias" orderSummary :: members)).checkLinks.isOk)
open scoped Cohesive.Entity Cohesive.ExpressionSyntax
private def stale := query InventoryItem "inventory/summary" 2 {
  select { sku := entity.sku available := entity.available }
}
private def conflict := query InventoryItem "inventory/summary" 1 {
  select { sku := entity.sku }
}
#guard !((offered (.invoke "stale" stale :: members)).checkLinks.isOk)
#guard !((offered (.invoke "conflict" conflict :: members)).checkLinks.isOk)
#guard !exposes (.jsonLines "internal" Benchmark.putBack)
#guard !exposes (.jsonLines "raw" submit)
#guard !exposes (.jsonLines "raw" Benchmark.details)
#guard !exposes (.jsonLines "raw" Benchmark.fulfill)
#guard !exposes (.post "submit" "/orders/{id}/submit" (.invoke { submitOrder with id := "other" }
  (.fixed ())) (respond { submitted => 200, notDraft => 409 }))
#guard exposes (.post "again" "/v2/{id}/submit" (.action submit (.fixed ()) orderSummary)
  (respond { submitted => 200, notDraft => 422 }))

-- The service can be inspected with no listeners, and declaration order
-- and endpoint order do not change its portable operation set.
#guard (do
  let a ← application.lower
  let b ← ({ offered members.reverse with apis := [] } : Application).lower
  return a.service?.isSome && a.service? == b.service? && b.endpoints.isEmpty &&
    a.requirements.contains .«service-operations» : Except String Bool).toOption == some true

example : True := by
  fail_if_success
    let _ := Service.action "wrong" submit stockSummary
  fail_if_success
    let _ := Endpoint.get "wrong" "/orders/{id}" (.invoke submitOrder (.fixed ()))
  trivial

#eval ({ Remainder.deployment with application := shipping } : Infra.Deployment).exportVerified
