import Examples.Protocols
import Examples.ConfigurationSync

#eval Restock.Protocols.inspect

open ConfigurationSync in
#eval show IO Unit from do
  let bound ← IO.ofExcept (linked.mapError (Lean.toJson · |>.compress))
  IO.println (Lean.toJson bound).pretty
  for (label, state) in [("lost report", lost), ("retried", recovered)] do
    let sender := Cohesive.encode sync.senderSchema.shape state.sender
    let receiver := Cohesive.encode sync.receiverSchema.shape state.receiver
    IO.println s!"{label} | {sender.compress} | {receiver.compress}"
