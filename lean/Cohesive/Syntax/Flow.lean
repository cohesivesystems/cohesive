import Cohesive.Portable.Flow
import Cohesive.Syntax.Workflow

/-! Named directions over the existing node selectors. The optional via
clause selects a protocol role, never a provider or physical transport. -/
namespace Cohesive.Portable
open Lean

private def flowsKeyword := Parser.nonReservedSymbol "flows" (includeIdent := true)

/-- A declaration keeps its own location even when several appear in one block. -/
declare_syntax_cat flowDirection
/-- A named direction, optional protocol role and requirements record. -/
scoped syntax str num &"from" term:max &"to" term:max
  (&"via" term:max)? term:max : flowDirection

/-- Declare a list of first-class logical flows with named identities and revisions. -/
scoped syntax:lead atomic(flowsKeyword "{") flowDirection+ "}" : term

macro_rules
  | `(flows { $[$items:flowDirection]* }) => do
    let entries ← items.mapM fun item => withRef item do
      let `(flowDirection| $id:str $rev:num from $src:term to $dst:term $[via $role:term]? $req:term) :=
        item | Macro.throwErrorAt item "expected a flow direction"
      let via ← match role with
        | some r => `(some $r)
        | none => `(none)
      `(({ target := ⟨$id, $rev⟩, origin := $src, destination := $dst,
            connection := .direct $via, requires := $req, location := location% } : Flow.Declaration))
    `([$entries,*])

end Cohesive.Portable
