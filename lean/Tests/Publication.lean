import Examples.Remainder

/-! Test a second measure on a different entity revision from the dispatch benchmark. -/
namespace PublicationTests
open Cohesive Cohesive.Storage Cohesive.Infra Cohesive.Portable Remainder
open scoped Cohesive.ExpressionSyntax Cohesive.TransitionSyntax

def available : KeyedMeasure Purchase where
  id := "example/available"
  revision := 1
  source := location%
  cases := [
    (transitionExpr% entity.status == .packed && entity.held == true, transitionExpr% entity.released),
    (transitionExpr% entity.status == .packed, transitionExpr% entity.remaining)]
  otherwise := .lit 0

def output := publishInTransaction available
  (table := "available_orders") (keyColumn := "order_key")
  (value := "units") (key := "id") (path := "/available/{id}")

def withView (view : Publication) : Deployment := { Remainder.deployment with
  infrastructure := { Remainder.deployment.infrastructure with publication? := some view } }

#guard !(withView { output with path := "/orders/{id}" }).assurance.isOk
#guard !(withView { output with value := "id" }).assurance.isOk
#guard !(withView { output with path := "/bad/../{id}" }).assurance.isOk
#guard (withView output).assurance.isOk
#guard available.eval (row{ id := "k", partition := "local", status := Status.member "packed",
  held := true, remaining := 3, released := 1, cancelledQuantity := 0 }) == 1

#eval (withView output).exportVerified
end PublicationTests
