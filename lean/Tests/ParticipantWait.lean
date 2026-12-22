import Examples.StockReview

/-! An exact registration does not make a different workflow or signal contract compatible. -/
open Cohesive Cohesive.Protocol Cohesive.Portable StockReview

private def admit (rs : List Reaction) (journal := true) : Except String Unit := do
  let some binding := (← deployment).participant? | throw "expected owner"
  discard <| { binding with reactions := rs }.lower app Benchmark.database.connection journal

#guard (admit reactions).isOk
#guard (admit reactions false).toOption.isNone
#guard (admit [onMessage decision as msg resume receipt(msg.workflowId, msg.registration)]).toOption.isNone
#guard (admit [onMessage acknowledged as msg resume review(msg.workflowId, msg.registration)]).toOption.isNone
#guard (admit [onMessage decision as msg resume review(msg.workflowId, msg.workflowId)]).toOption.isNone
