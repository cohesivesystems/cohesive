import Examples.LoadSearch
import Examples.OrderSplit

/-! Check the physical channel decisions on the actual linked maintenance graphs. -/
namespace FeedChannelChecks
open Cohesive Cohesive.Portable

private def mixed := (LoadSearch.changes.channels LoadSearch.capture).toOption
private def split := (OrderSplit.syncOrders.channels OrderSplit.capture).toOption

-- The cursor identity can change independently of the ordering domain. Only
-- the PostgreSQL sources get feedback. Every decision points into this graph.
#guard mixed.any fun plans =>
  plans.map (·.feed?) == [some "facilities", some "load-events", some "stops"] &&
  plans.map (·.channel.flows.size) == [1, 2, 2] &&
  LoadSearch.changes.graph.toOption.any fun (_, flows) =>
    plans.all fun p =>
      p.accepted && p.channel.scope == LoadSearch.changes.target &&
      p.channel.flows.all (fun id => flows.any (·.declaration.target == id)) &&
      p.channel.selected?.any fun v => v.ordering == .named p.input &&
        v.target == (if p.input == "facilities" then Mongo.stream.profile.provider
                     else Postgres.pgoutput.profile.provider)

-- A single retained orders cursor covers both destinations and one receipt.
-- Neither destination can independently settle the shared input.
#guard split.any fun plans =>
  plans.map (·.input) == ["lines", "orders", "products"] &&
  plans.map (·.channel.flows.size) == [2, 3, 2] &&
  plans.all fun p =>
    p.accepted && p.feed?.isNone && p.resource == "events" && p.channel.progress == .coupled &&
    p.channel.selected?.any fun v =>
      v.facilities.contains .coupledProgress && !v.facilities.contains .independentFlows

-- The common matcher refuses to infer independent progress from a coupled
-- checkpoint or to combine a queue's durability with a different history.
private def timed := { LoadSearch.changes with requirements.minRetentionMs := 1000 }
#guard (timed.executionPlans LoadSearch.capture).toOption.isNone
#guard (LoadSearch.changes.executionPlans LoadSearch.capture).toOption.any fun plans =>
  plans.map (·.input?) == [some "facilities", some "loads", some "stops"] &&
  plans.all fun p =>
    p.authority == "warehouse" && p.target == LoadSearch.changes.target &&
    if p.input? == some "facilities" then
      p.confirmation?.isNone && p.delivery == [.acquire, .compute, .commit]
    else
      p.confirmation? == some [.acquire, .acknowledge, .commit] &&
      p.delivery == [.acquire, .compute, .commit, .acquire, .acknowledge, .commit]

private def timedReports := (timed.channels LoadSearch.capture).toOption
#guard timedReports.any fun plans =>
  plans.all fun p =>
    !p.accepted && p.channel.alternatives.all fun a =>
      a.rejections.map (·.reason) == #[.history 1000 none] &&
      a.rejections.all (·.source == "Examples/LoadSearch.lean")

#guard timed.graph.toOption.any fun (_, flows) =>
  timedReports.any fun reports =>
    reports.any fun p => p.input == "loads" &&
      p.channel.alternatives.any fun a =>
        let linked := flows.filter (fun f => p.channel.flows.contains f.declaration.target)
        let v := { a.variant with historyMs := some 1000 }
        let channel : Channel := { target := p.channel.channel, variants := [v] }
        let without := fun x => { v with facilities := v.facilities.erase x }
        let alternatives := { channel with variants := [a.variant,
          { without .durablePending with target := ⟨"history-only", 1⟩ }] }
        linked.size == 2 &&
        (channel.assess linked .coupled).toOption.any (·.selected? == some v) &&
        (channel.assess linked).toOption.any (·.selected?.isNone) &&
        (alternatives.assess linked .coupled).toOption.any (·.selected?.isNone) &&
        [Channel.Facility.coupledProgress, .occurrenceIdentity, .durablePending, .reliableRetry].all
          fun x =>
            let changed := { channel with variants := [without x] }
            (changed.assess linked .coupled).toOption.any
              fun report => report.alternatives.all fun alt =>
                alt.rejections.any (·.reason == .missing x)

-- A valid channel cannot supply missing transaction boundaries on MongoDB.
private def aligned := { LoadSearch.changes with requirements.guarantees := [.transactionAligned] }
#guard (aligned.channels LoadSearch.capture).toOption.any fun plans =>
  plans.all fun p => p.channel.selected?.isSome && p.accepted == (p.input != "facilities")

end FeedChannelChecks
