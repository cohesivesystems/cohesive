import Cohesive.Protocol.Conversation
import Cohesive.Syntax.Workflow

namespace Cohesive.Protocol
open Lean Cohesive.Portable

private def exchangeKeyword := Parser.nonReservedSymbol "exchange" (includeIdent := true)

/-- One named direction. The two ports, flow and observation type all
come from this declaration. The source location survives lowering. -/
scoped syntax:lead atomic(exchangeKeyword str num) &"from" term:max &"to" term:max
  &"carrying" term:max &"requires" term:max : term

macro_rules
  | `(exchange $id:str $rev:num from $src:term to $dst:term carrying $fields:term requires $policy:term) =>
    `(({ target := ⟨$id, $rev⟩, sender := $src, receiver := $dst, fields := $fields,
         requires := $policy, location := location% } : Exchange))

end Cohesive.Protocol
