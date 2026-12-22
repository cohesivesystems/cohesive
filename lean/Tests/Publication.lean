import Examples.Remainder
import Examples.Cutover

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

def published := materialize available {
  key := id
  maintenance := .transactional
}

def dispatchApi : Api where
  name := "dispatch"
  endpoints := [
    .get "direct" "/direct/{id}" available,
    .get "available" "/available/{id}" published,
    .get "alias" "/alias/{id}" published
  ]

def output := store published (.postgres Benchmark.database) {
  table := "available_orders"
  columns := { id := "order_key", units := "count_units" }
}

-- A second, private result from the same root. The source update maintains both.
def statusOnly := query Purchase "example/hidden" 1 {
  select { state := entity.status, ref := entity.id }
}
def hidden := materialize statusOnly { key := ref, maintenance := .transactional }
def privateStore := store hidden (.postgres Benchmark.database) { table := "internal_state" }

def withViews (stores : List ViewStore) (api := dispatchApi) : Deployment := { Remainder.deployment with
  application := { service with
    entities := [{ Remainder.orders with concurrency := .serialized, queries := [summary, available] },
                 Benchmark.inventory, lines]
    apis := service.apis ++ [api] }
  infrastructure := { Remainder.deployment.infrastructure with materializations := stores } }

#guard !(withViews []).assurance.isOk
#guard !(withViews [output, output]).assurance.isOk
#guard !(withViews [output, { privateStore with table := output.table }]).assurance.isOk
#guard !(withViews [{ output with resource := "wrong" }]).assurance.isOk
#guard !(withViews [{ output with columns := [("id", "units")] }]).assurance.isOk
#guard !(withViews [{ output with columns := [("bad", "test")] }]).assurance.isOk
#guard !(withViews [output] { name := "invalid", endpoints := [.get "dup" "/orders/{id}" published] }).assurance.isOk
#guard !(withViews [output] { name := "invalid", endpoints := [.get "bad" "/bad/../{id}" published] }).assurance.isOk
private def conflict := query Purchase "example/available" 1 {
  select { id := entity.id, units := entity.remaining }
}
private def other := materialize conflict { key := id maintenance := .transactional }
#guard !(withViews [{ output with model := other }]).assurance.isOk
private def collision := query Purchase "orders/cancel" 1 {
  select { id := entity.id, units := entity.remaining }
}
#guard !(withViews [{ privateStore with model := materialize collision {
  key := id maintenance := .transactional } }] { name := "private", endpoints := [] }).assurance.isOk
#guard (withViews [privateStore] { name := "private", endpoints := [] }).assurance.isOk
#guard (withViews [output, privateStore]).assurance.isOk

-- Only the table form uses the contextual keyword. Entity placement is still
-- a normal Lean function, including when partially applied or shadowed.
example : (store Purchase (.postgres Benchmark.database)).resource =
    Benchmark.database.connection := rfl
example : output.columns = [("id", "order_key"), ("units", "count_units")] := rfl
example : privateStore.columns = [] := rfl
example (store : Nat → Nat) : store 1 = store 1 := rfl

example : True := by
  fail_if_success
    let _ := store Purchase (.postgres Benchmark.database) { table := "wrong_subject" }
  fail_if_success
    let _ := store published (.postgres Benchmark.database)
  fail_if_success
    let _ := store published (.postgres Benchmark.database) (indexes := [])
  fail_if_success
    let _ := store published (.postgres Benchmark.database) {
      table := "test"
      columns := { id := "first", id := "second" }
    }
  fail_if_success
    let _ := materialize available { key := units maintenance := .transactional }
  fail_if_success
    let _ := materialize available { key := unknown maintenance := .transactional }
  fail_if_success
    let _ := store published (.postgres Benchmark.database) {
      table := "test"
      columns := { missing := "does_not_exist" }
    }
  fail_if_success
    let _ := Endpoint.post "bad" "/bad/{id}" published
  trivial

example : available.eval [row{ id := "k", partition := "local", status := Status.member "packed",
    held := true, remaining := 3, released := 1, cancelledQuantity := 0 }] ⟨"local", "k"⟩ =
    some ("k", 1, true, Status.member "packed", "held", ()) := rfl

#guard (Freshness.bounded 3000).admits none
#guard (Freshness.bounded 3000).admits (some 3000)
#guard !(Freshness.bounded 3000).admits (some 3001)
#guard !(Freshness.bounded 3000).admits (some (-1))
#guard Freshness.eventual.admits (some 3001)

def deferred (policy : Freshness) : Deployment :=
  let m := materialize available { key := id maintenance := .asynchronous policy }
  let api : Api := { name := "dispatch", endpoints := [
    .get "available" "/available/{id}" m, .get "direct" "/direct/{id}" available] }
  withViews [{ output with model := m }, privateStore] api

#guard !(deferred (.bounded 0)).assurance.isOk
#guard !(deferred (.bounded 2147483648)).assurance.isOk
#guard (deferred .eventual).assurance.isOk
#guard (deferred (.bounded 500)).assurance.isOk

#eval (withViews [output, privateStore]).exportVerified
#eval (deferred (.bounded 3000)).exportVerified
#eval (deferred .eventual).exportVerified

def reporting : Postgres := { Benchmark.database with connection := "reporting" }

def separate (mode : Maintenance) (db := reporting) : Deployment :=
  let m := materialize available { key := id maintenance := mode }
  let target := store m (.projection db) {
    table := "available_orders"
    columns := { id := "order_key", units := "count_units" }
  }
  let d := withViews [target, privateStore] { name := "dispatch", endpoints := [
    .get "available" "/available/{id}" m, .get "direct" "/direct/{id}" available] }
  { d with infrastructure := { d.infrastructure with
    resources := d.infrastructure.resources ++ [.projection db] } }

-- Capture still has one authority when the asynchronous view is stored elsewhere.
private def withSearch (db : Postgres) :=
  Picking.cutover (Picking.extend (separate (.asynchronous .eventual) db))
#eval (withSearch reporting).exportVerified
#guard !(withSearch { reporting with connection := "search" }).assurance.isOk

#guard !(separate .transactional).assurance.isOk
#guard !(separate (.asynchronous .eventual) { reporting with durability := .asynchronous }).assurance.isOk
#guard (separate (.asynchronous .eventual)).assurance.isOk
#eval (separate (.asynchronous (.bounded 3000))).exportVerified
#guard (deferred .eventual).executionPlans.toOption.any fun plans =>
  plans.map (·.delivery) == [[.acquire, .compute, .commit]]
#guard (separate (.asynchronous .eventual)).executionPlans.toOption.any fun plans =>
  plans.map (·.delivery) == [[.acquire, .compute, .commit, .acknowledge]]
#guard (separate .transactional).executionPlans.toOption.isNone
end PublicationTests
