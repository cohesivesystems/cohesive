import Examples.Cutover

/-! Deployment rejection examples independent of the native host. -/
namespace Picking
open Cohesive Cohesive.Infra

private def tested := cutover (History.extend (extend Remainder.deployment))

private def accepts (change : PagePublication → PagePublication) : Bool :=
  let d := { tested with infrastructure := { tested.infrastructure with
    pagePublication? := tested.infrastructure.pagePublication?.map change } }
  d.assurance.toOption.isSome

#guard accepts id
#guard !accepts fun p => { p with endpoint? := some "absent" }
#guard !accepts fun p => { p with alias := "all,*" }
#guard !accepts fun p => { p with column := "priority" }
#guard !accepts fun p => { p with items := p.column }
#guard !accepts fun p => { p with maxKeys := 0 }
#guard !accepts fun p => { p with control? := some "/locations/A/pick-list" }
#guard !accepts fun p => { p with control? := some "/picking-imports/archive-01" }
#guard (worker Remainder.deployment).assurance.isOk
#guard (served (extend Remainder.deployment)).assurance.isOk
#guard !(worker Remainder.deployment).application.checkLinks.isOk
#guard !accepts fun p => { p with endpoint? := none }
#guard !accepts fun p => { p with computation? := some allEligible }
#guard !accepts fun p => { p with computation? := some (.ordered "invalid" 0 page) }
#guard !accepts fun p => { p with computation? := some (.ordered "changed" 1 ({ page with take? := some 49 } : Cohesive.Portable.OrderedView pickList)) }
#guard !accepts fun p => { p with computation? := some (.ordered "changed" 1 page { maxBytes := 100 }) }
#guard !accepts fun p => { p with computation? := some (.ordered "changed" 1 page { maxRows := 1 }) }

-- The worker must link the authored definition, even without an HTTP reader.
open Cohesive.Portable
open scoped Cohesive.RelationSyntax
private def unrelated := CatalogQuery.mk "warehouse/eligible" 1 location% site
#guard !(let d := worker Remainder.deployment
         { d with application := { d.application with queries := [unrelated] } } : Deployment).assurance.isOk

private def acceptsSet (plans : List PagePublication) : Bool :=
  let d := workers Remainder.deployment
  { d with infrastructure := { d.infrastructure with keyedPublications? := some plans } }.assurance.isOk

#guard (workers Remainder.deployment).assurance.isOk
#guard acceptsSet [perPriority, perSite]
#guard !acceptsSet []
#guard !acceptsSet [perPriority, perPriority]
#guard !acceptsSet [perSite, { perPriority with alias := perSite.alias }]
#guard !acceptsSet [{ perSite with keyFields? := some [("site", "location")] }]
#guard !acceptsSet [{ perPriority with keyFields? := some [("rank", "location")] }]
#guard !acceptsSet [{ perPriority with keyFields? := some [("rank", "partition")] }]

end Picking
