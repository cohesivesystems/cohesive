import Cohesive.Relations.PageSource
import Examples.Cutover
open Cohesive Cohesive.Infra

private def whole := Picking.cutover (Picking.extend Remainder.deployment)
private def incremental := { whole with infrastructure :=
  { whole.infrastructure with incrementalPages? := some {} } }

#guard whole.pageSourceNeeds.length == 4
#guard incremental.missingPageSourceGuarantees whole.pageSourceNeeds ==
  [.previousAndCurrentKeys, .boundedLookup]
#guard incremental.missingPageSourceGuarantees incremental.pageSourceNeeds true ==
  [.exactScale, .writerIntent, .atomicCorrection, .resumableBatches]
#guard incremental.missingPageSourceGuarantees
  ((incremental.pageSourceNeeds true).erase .writerIntent) true == [.writerIntent]
#guard (incremental.bindPageSource (incremental.pageSourceNeeds true) true).isOk
#guard !(incremental.bindPageSource whole.pageSourceNeeds).isOk
