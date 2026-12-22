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

open Cohesive.Protocol.Conversation
open scoped Cohesive.ExpressionSyntax

private def address : ReplyRoute := ⟨reviewProtocol.target, answer.target, "wait-1"⟩
#guard (address.bind released).toOption.isNone
#guard ({ address with registration := "" }.bind answer).toOption.isNone
#guard (do
  let request := observe ask ⟨reviewProtocol.target, "order", 0⟩ 90 "request"
    row{ orderId := "A-1" } (some address)
  let .message received := request.input | throw "missing request"
  let reply ← answerReview received ⟨reviewProtocol.target, "order", 1⟩ 100 "response" true
  let .message message := reply.input | throw "message expected"
  unless message.inReplyTo? == some address && message.payload == Lean.Json.mkObj [("approved", .bool true)]
    do throw "expected out-of-band reply address"
  pure () : Except String Unit).isOk
#guard (do
  let target ← address.bind answer
  target.reply ⟨⟨"other", 1⟩, "order", 0⟩ 100 "response" row{ approved := true }
    : Except String Observation).toOption.isNone

#check_failure (onMessage released as msg resume review matching input => input.dueAt == msg.order)
#check_failure (onMessage answer as msg resume review matching input => input.orderId == msg.approved)
#check_failure (onMessage released as msg resume review matching input => input.missing == msg.order)
