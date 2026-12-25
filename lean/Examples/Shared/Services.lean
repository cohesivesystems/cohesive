import Examples.Remainder

/-!
# Fulfillment services

An explicit catalog can be inspected before choosing a protocol. HTTP
aliases and line methods share it. Unpublished compensation steps stay
private, including when another workflow references them.
-/
namespace FulfillmentServices
open Cohesive Cohesive.Portable

/-- The result must be a point projection of the same order. -/
def submitOrder := Service.action "submit" submit orderSummary

/-- The portable service has its own revision and no route information. -/
def orders : Service where
  id := "fulfillment/orders"
  revision := 1
  operations := [
    .invoke "getOrder" orderSummary,
    .invoke "createOrder" draft,
    submitOrder,
    .view "details" Benchmark.details,
    .admit "fulfill" Benchmark.fulfill
  ]

/-- The same service can have several public route names and response policies. -/
def publicApi : Api where
  name := "public"
  endpoints := [
    .post "draft" "/orders" draft,
    .get "order" "/orders/{id}" orderSummary,
    .post "submit" "/orders/{id}/submit" (.invoke submitOrder (.fixed ()))
      (respond { submitted => 200, notDraft => 409 }) ]

/-- This transport offers only a subset. The caller cannot invoke the private transition. -/
def localApi : Api where
  name := "local"
  endpoints := [.jsonLines "find" orderSummary, .jsonLines "new" draft]

/-- Use the original views and admission contract without any wrapper. -/
def application : Application :=
  { Benchmark.service with
    id := "fulfillment/service-example"
    revision := 1
    service? := some orders
    apis := [publicApi, Benchmark.viewApi, Benchmark.workflowApi Benchmark.fulfill, localApi] }

/-- A command and its committed observation. -/
def shipOrder := Service.action "ship" Remainder.ship Remainder.summary

/-- A workflow and its singleton observation before commit. -/
def cancelOrder := Service.transaction "cancel" Remainder.cancelRemainder Remainder.balance

/-- The same transaction abstraction can expose a read-only workflow. -/
def getBalance := Service.transaction "balance" Remainder.lookupBalance Remainder.balance

/-- A second independent application using the existing receipt-backed store. -/
def shipping : Application :=
  { Remainder.service with
    id := "fulfillment/shipping-example"
    service? := some {
      id := "fulfillment/shipping"
      revision := 1
      operations := [shipOrder, cancelOrder, getBalance] }
    apis := [{ name := "shipping", endpoints := [
      .post "ship" "/orders/{id}/ship" (.invoke shipOrder .json)
        (respond { applied => 200, conflict => 409 }),
      .post "cancel" "/orders/{id}/cancel-remainder" (.atomic cancelOrder)
        (respond { ok => 200, missing => 404, conflict => 409 }),
      .get "balance" "/orders/{id}/reservation-balance" (.atomic getBalance)
        (respond { found => 200, missing => 404 }) ] }] }

end FulfillmentServices
