import Examples.Remainder

/-! One ordinary query exposed directly and through transactional maintenance. -/
namespace PublicationTests
open Cohesive Cohesive.Storage Cohesive.Infra Cohesive.Portable Remainder
open scoped Cohesive.Entity Cohesive.ExpressionSyntax

def available := query Purchase "example/available" 1 {
  select {
    id := entity.id
    units := if entity.status == .packed then
               if entity.held then entity.released else entity.remaining
             else 0
    held := entity.held
    state := entity.status
    label := if entity.held then "held" else "free"
  }
}

def output := materialize available {
  table := "available_orders"
  key := "id"
  keyColumn := "order_key"
  maintenance := .transactional
  path := "/available/{id}"
}

def direct : Application := { service with
  entities := [{ Remainder.orders with concurrency := .serialized, queries := [summary, available] },
               Benchmark.inventory, lines]
  apis := service.apis ++ [{ name := "direct", endpoints := [.get "direct" "/direct/{id}" available] }] }

def withView (view : Publication) : Deployment := { Remainder.deployment with
  application := direct
  infrastructure := { Remainder.deployment.infrastructure with publication? := some view } }

#guard !(withView { output with path := "/orders/{id}" }).assurance.isOk
#guard !(withView { output with key := "units" }).assurance.isOk
#guard !(withView { output with keyColumn := "units" }).assurance.isOk
#guard !(withView { output with path := "/bad/../{id}" }).assurance.isOk
private def conflict := query Purchase "example/available" 1 {
  select { id := entity.id, units := entity.remaining }
}
#guard !(withView { output with «query» := conflict }).assurance.isOk
#guard (withView output).assurance.isOk

example : available.eval [row{ id := "k", partition := "local", status := Status.member "packed",
    held := true, remaining := 3, released := 1, cancelledQuantity := 0 }] ⟨"local", "k"⟩ =
    some ("k", 1, true, Status.member "packed", "held", ()) := rfl

#eval (withView output).exportVerified
end PublicationTests
