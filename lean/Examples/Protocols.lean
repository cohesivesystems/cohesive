import Examples.Multiplex
import Examples.Receivers

/-! A durable handoff riding on the ordered session. The two ACKs
have different meanings. Only the inbox response retires pending work. -/
namespace Restock.Protocols
open Cohesive Cohesive.Portable Cohesive.Protocol Multiplex

/-- Pin the exact lower configuration for each logical direction. -/
def connection : Protocol.Route := ⟨Multiplex.network, reliable.target⟩

/-- Require source capture and a serialized remote inbox. The relay must
restart, retry and eventually get a response on an available connection. -/
def handoff : Protocol := {
  target := ⟨"restock/handoff", 1⟩
  data := connection
  feedback := connection
  rule := .outbox ⟨"restock/durable-capture", 1⟩ ⟨"restock/atomic-inbox", 1⟩
  progress := some ⟨"restock/relay-recovery", 1⟩
}

/-- Keep the carrier plan so all underlying pins remain visible. -/
def delivery : Except Protocol.Error Protocol.Plan := do
  let lower ← carrier
  Protocol.compile ⟨"restock/delivery", 1⟩ [.composed lower] [handoff]

/-- A real typed dispatch candidate for the planning transition. -/
def request (units : Int) : Except String RelationalFlow.Invocation := do
  let linked ← Restock.plan
  let some route := linked.routes.find? (·.composition.target == samples.target)
    | throw "missing restock route"
  let fact := Restock.reservation units
  let some i ← (route.prepare fact).mapError (Lean.toJson · |>.compress)
    | throw "no matching invocation"
  return i

/-- The lower session recovers a lost data packet and confirms transport.
The remote inbox writes once. Its independent reply is lost at teardown. -/
def lostResponse (i : RelationalFlow.Invocation) : Outbox.Transfer :=
  let sent := handoff.rule.run Unit i [.timeout]
  let stored := Ordered.carry Outbox.feedback sent ([.drop 0] ++ retryRound)
  Ordered.carry Outbox.feedback stored [.drop 0]

/-- Restart the relay. Deliver both directions over fresh sessions even
though each transport loses its own cumulative ACK. -/
def resume (c : Outbox.Transfer) : Outbox.Transfer :=
  let pending := Outbox.run (Outbox.restart c) [.timeout]
  let replayed := Ordered.carry Outbox.feedback pending [.deliver 0, .drop 0]
  Ordered.carry Outbox.feedback replayed [.deliver 0, .drop 0]

/-- Observe the separation between inbox acceptance and atomic command settlement. -/
def inspect : IO Unit := do
  let p ← IO.ofExcept (delivery.mapError (Lean.toJson · |>.compress))
  IO.println (Lean.toJson p).pretty
  let i ← IO.ofExcept (request 7)
  let before := lostResponse i
  let after := resume before
  for (label, state) in [("lost reply", before), ("recovered", after)] do
    IO.println s!"{label} | pending {state.sender.isSome} | inbox {state.receiver.isSome}"
  let linked ← IO.ofExcept (app.linkFlows [samples])
  let report ← IO.ofExcept ((p.channel.assess linked.flows).mapError (Lean.toJson · |>.compress))
  IO.println (Lean.toJson report).pretty

end Restock.Protocols
