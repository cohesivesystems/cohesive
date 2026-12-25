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
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax

example : page = {
    collection := path% picks
    descending? := some (path% priority)
    orderBy := path% orderId
    take? := some 50
    columns := projection fun row => { orderId := row.orderId priority := row.priority }
  } := rfl

-- Omitting the priority and prefix recovers the original full ascending view.
example : (orderedView pickList fun root => {
    from p in root.picks orderBy p.orderId asc select { orderId := p.orderId }
  }) = (view pickList fun root =>
    for p in root.picks orderBy p.orderId => { orderId := p.orderId }) := rfl

example : perSite = publishBy siteOrders Assignment
    (projection fun a => { rank := a.priority site := a.location })
    "search" "warehouse-site-orders" := rfl

example : publishKeyed allEligible Assignment (fun a => a.location) "search" "orders"
    (maxKeys := 12) = publishKeyed allEligible Assignment (path% location) "search" "orders"
    (maxKeys := 12) := rfl

-- A one-field record still binds a named parameter, even for a text field.
example : publishKeyed allEligible Assignment (fun a => { site := a.location })
    "search" "orders" (maxKeys := 12) = publishBy allEligible Assignment
    (projection fun a => { site := a.location }) "search" "orders" (maxKeys := 12) := rfl

example : True := by
  fail_if_success
    let _ := orderedView pickList fun r => {
      from p in r.picks orderBy r.orderId asc select { id := p.orderId } }
  fail_if_success
    let _ := orderedView pickList fun r => {
      from r in r.picks orderBy r.orderId asc select { id := r.orderId } }
  fail_if_success
    let _ := orderedView pickList fun r => {
      from p in r.picks orderBy p.orderId desc p.orderId asc select { id := p.orderId } }
  fail_if_success
    let _ := publishKeyed siteOrders Assignment (fun a => { site := wrong.location })
      "search" "orders"
  trivial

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
