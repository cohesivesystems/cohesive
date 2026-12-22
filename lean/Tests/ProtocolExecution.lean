import Examples.Tender

/-! Differential cases include every participant's observable projection,
both deadline winners and replay before time checks. -/
open Cohesive Cohesive.Portable Cohesive.Protocol Cohesive.Protocol.Conversation Freight
open scoped Cohesive.ExpressionSyntax
open Lean (Json toJson)

private def snapshot (s : Instance) : Except String Json := do
  let views ← [broker, Freight.carrier, manager].mapM fun role => s.view role
  return Json.mkObj [("views", toJson views), ("status", toJson s.status)]

private def cases (p : Program) (observations : List Observation) : Except String Json := do
  let mut state ← (p.start "t1" 10).mapError (toJson · |>.compress)
  let initial ← snapshot state
  let mut steps := #[]
  for o in observations do
    match state.accept o with
    | .error reason =>
      steps := steps.push (Json.mkObj [("observation", toJson o), ("error", toJson reason)])
    | .ok next =>
      state ← (p.restore "t1" next.save).mapError (toJson · |>.compress)
      steps := steps.push (Json.mkObj [("observation", toJson o), ("expected", ← snapshot state)])
  return Json.mkObj [("initial", initial), ("steps", toJson steps)]

private def vectors : Except String Json := do
  let p ← (tender.bind (·.compile)).mapError (toJson · |>.compress)
  let atStep := fun n => Ticket.mk p.target "t1" n
  let sent := observe offer (atStep 0) 20 "quote" row{ cents := 20000 }
  let due := 86400020
  let timer : Observation := ⟨atStep 1, due, .timeout⟩
  let proposed := observe counter (atStep 1) due "reply" row{ cents := 21000 }
  let ask := observe review (atStep 2) due "task" row{ cents := 21000 }
  let later := due + 365 * 86400000
  let approved := observe approve (atStep 3) later "approval" ()
  let route : ReplyRoute := ⟨p.target, counter.target, "wait-1"⟩
  let request := observe offer (atStep 0) 20 "quote" row{ cents := 20000 } (some route)
  let .message received := request.input | throw "expected request"
  let addressed ← (← received.replyAddress counter).reply (atStep 1) due "response" row{ cents := 21000 }
  let changed ← (← {route with registration := "wait-2"}.bind counter).reply
    (atStep 1) due "response" row{ cents := 21000 }
  let wrong : Observation := ⟨atStep 1, due, .message
    ⟨"wrong", Freight.carrier, counter.target, .null, none, some { route with message := offer.target }⟩⟩
  let paths ← [
    [sent, sent, { timer with timeMs := due - 1 }, { proposed with timeMs := due + 1 },
     { proposed with timeMs := 19 }, { proposed with ticket.instanceId := "foreign" },
     { proposed with ticket.protocol.revision := 9 }, { approved with ticket := atStep 1 },
     ⟨atStep 1, due, .message ⟨"bad", manager, counter.target, .null, none, none⟩⟩,
     ⟨atStep 1, due, .message ⟨"bad", Freight.carrier, counter.target, .null, none, none⟩⟩,
     proposed, timer, observe counter (atStep 1) due "reply" row{ cents := 21001 },
     observe review (atStep 2) due "task" row{ cents := 21001 }, ask,
     ⟨atStep 3, later, .timeout⟩, approved, { proposed with timeMs := later }, approved,
     ⟨atStep 4, later, .timeout⟩],
    [sent, timer, timer, proposed],
    [request, wrong, proposed, changed, addressed, addressed, changed, ask],
    [sent, observe decline (atStep 1) 21 "decline" row{ reason := "busy" }],
    [sent, proposed, ask, observe refuse (atStep 3) later "no" row{ reason := "budget" }]
  ].mapM (cases p)
  return Json.mkObj [("program", toJson (← p.deploy (.sqlite "tenders"))), ("paths", toJson paths)]

def main : IO Unit := do
  IO.println (← IO.ofExcept vectors).compress
