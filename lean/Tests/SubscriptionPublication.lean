import Examples.LoadSearch
import Examples.OrderSplit

/-! Admission of a downstream publication provider for the four combinations
of one or many extents and cursor or receipt settlement, plus two
views with different revisions over one independent catalog. -/
open Cohesive Cohesive.Portable

private def profile : Adapter PublicationSettings PublicationCapabilities :=
  { SQLite.publication with profile.provider := ⟨"example/warehouse", 1⟩ }

private def placement (adapter : Adapter PublicationSettings PublicationCapabilities) :
    Except String (Wire.Runtime.SubscriptionPlacement ChangeFeedProvider) := do
  return { source := .postgres "events", publication := ← publicationStore "local" adapter {} }

#guard OrderSplit.localDeployment.isOk
#guard (OrderSplit.localOrders.channels OrderSplit.localCapture).toOption.any fun reports =>
  reports.length == 3 && reports.all fun r =>
    r.accepted && r.channel.selected?.any (·.evidence == SQLite.publication.profile.provider)
#guard OrderSplit.localOrders.realize {
  source := .postgres "local", publication := .sqlite "local" } matches .error "mixed feed providers for local"
#guard LoadSearch.changes.realize {
  source := .feeds LoadSearch.feeds, publication := .sqlite "ops" } matches .error "mixed feed providers for ops"

private def exportCases (consumer : Subscription) : IO Unit := do
  let base ← IO.ofExcept (placement profile >>= consumer.realize)
  IO.println (Lean.toJson base).compress
  IO.println (← IO.ofExcept consumer.streamRefs).compress
  let facts := profile.profile.capabilities.guarantees
  for fact in facts do
    let weaker := { profile with profile.capabilities.guarantees := facts.erase fact }
    let expected := match placement weaker >>= consumer.realize with
      | .error reason => some reason
      | .ok _ => none
    IO.println (Lean.toJson (fact, expected)).compress

#eval show IO Unit from do
  for s in [LoadSearch.changes, OrderSplit.syncOrders] do
    for policy in [Wire.Runtime.SourceSettlement.cursor, .explicit] do
      -- Exercise exact site escaping in a scoped ID, including a literal backslash.
      let maintain := match s.maintain, policy with
        | .view q id loc, .cursor => .view q { id with id := "a/é\\t\x08\t\x0c" } loc
        | m, _ => m
      exportCases { s with maintain, settlement := policy }
  exportCases LoadSearch.numbers
  exportCases LoadSearch.keys
