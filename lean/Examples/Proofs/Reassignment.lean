import Examples.Reassignment

/-! Admission is checked before installing writer triggers or exposing controls. -/
namespace Picking
open Cohesive Cohesive.Infra

private def history := History.extend (extend Remainder.deployment)
private def tested := reassignment (cutover history)
private def accepts (change : Reassignment → Reassignment) : Bool :=
  let d := { tested with infrastructure := { tested.infrastructure with
    reassignment? := tested.infrastructure.reassignment?.map change } }
  d.assurance.toOption.isSome

#guard accepts id
#guard (reassignment history).assurance.toOption.isNone
#guard !accepts fun r => { r with column := "quantity" }
#guard !accepts fun r => { r with key := "sku" }
#guard !accepts fun r => { r with parentKey := "location" }
#guard !accepts fun r => { r with parent := r.subject }
#guard !accepts fun r => { r with keyLabel := "id" }
#guard !accepts fun r => { r with reviews := "/locations/A/pick-list" }
#guard !accepts fun r => { r with pageControl := r.reviewControl }
end Picking
