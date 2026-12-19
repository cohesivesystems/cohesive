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
#guard !accepts fun p => { p with endpoint := "absent" }
#guard !accepts fun p => { p with alias := "all,*" }
#guard !accepts fun p => { p with column := "priority" }
#guard !accepts fun p => { p with items := p.column }
#guard !accepts fun p => { p with maxKeys := 0 }
#guard !accepts fun p => { p with control := "/locations/A/pick-list" }
#guard !accepts fun p => { p with control := "/picking-imports/archive-01" }
end Picking
