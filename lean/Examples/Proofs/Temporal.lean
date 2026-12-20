import Examples.Receivers

/-! Logical clocks are synthetic. No host clock or physical cursor is consulted. -/
namespace TemporalChecks
open Cohesive Cohesive.Portable Cohesive.Temporal Restock Benchmark
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax

private def scope : IR.Ref := ⟨app.id, app.revision⟩

private def fact (id : String) (t : Time) (units := (10 : Int)) (sku := "SKU") : Occurrence :=
  ⟨scope, app.partition, id, t, .published StockReserved (some ⟨takeStock.id, takeStock.revision⟩),
    (sku, units, ())⟩

private def first := fact "a" ⟨5, 8⟩
private def late := fact "b" ⟨5, 12⟩
private def twin := fact "c" ⟨5, 8⟩
private def hidden := fact "d" ⟨5, 8⟩ 0 "NONSTOCK"
private def history := [first, late, first, hidden, fact "end" ⟨10, 10⟩, twin]

private def ids (w : Window) (facts := history) : Option (Array String) := do
  let linked ← plan.toOption
  let route ← linked.routes[0]?
  let work ← (route.prepareDuring w facts).toOption
  return work.map fun (i : RelationalFlow.Invocation) => i.key.origin.occurrence

#guard ids ⟨5, 10, 8, by decide⟩ == some #["a", "c"]
#guard ids ⟨5, 10, 12, by decide⟩ == some #["a", "b", "c"]
#guard ids ⟨10, 11, 12, by decide⟩ == some #["end"]
#guard ids ⟨5, 5, 12, by decide⟩ == some #[]
#guard ids ⟨5, 10, 7, by decide⟩ == some #[]
#guard ids ⟨5, 10, 12, by decide⟩ [late, first, late] == some #["b", "a"]

example : True := by
  fail_if_success have _ : Window := { start := 3, stop := 2, knownThrough := 10 }
  trivial

-- Composition drops quantity and SKU. Drift still invalidates a retry.
private def bulkOnly := relation {
  from s in demandSamples where s.bulk == true select { large := s.bulk }
}
private def cut : Window := { start := 5, stop := 10, knownThrough := 12 }
#guard (bulkOnly.during scope app.partition cut (fact "small" ⟨5, 6⟩ 3 :: history)).toOption.any
  fun rows => rows.map (·.value) == #[(true, ()), (true, ()), (true, ())]
private def bulkSnapshot := relation {
  from s in demandSamples.query where s.bulk == true select { large := s.bulk }
}
private def snapshot : List (Bool × Unit) :=
  bulkSnapshot.eval [("SKU", 3, ()), ("NONSTOCK", 20, ()), ("SKU", 10, ())]
#guard snapshot == [(true, ())]

private def conflict (a b : Occurrence) :=
  match bulkOnly.during scope app.partition cut [a, b] with
  | .error (.conflict origin) => origin == a.identity
  | _ => false
#guard conflict first (fact "a" first.time 11)
#guard conflict first { first with time := ⟨5, 13⟩ }
#guard conflict hidden (fact "d" hidden.time 8 "NONSTOCK")
#guard (ids cut [first, fact "a" first.time 11]).isNone
#guard (ids cut [first, fact "bad" first.time 0]).isNone

-- A query can span publishers. A flow must also prove its emitting site.
private def allReservations := Storage.Stream.events StockReserved
private def bySku := relation { from fact in allReservations select { item := fact.sku } }
private def other : Occurrence :=
  ⟨scope, app.partition, first.occurrence, first.time,
    .published StockReserved (some ⟨"other/reserve", 1⟩), ("SKU", 10, ())⟩
#guard (bySku.during scope app.partition cut [first, other, first]).toOption.any (·.size == 2)
#guard ids cut [first, other] == some #["a"]
private def unpinned := flow "bad/publisher" 1 from bySku to replenish
  requires { delivery := .atLeastOnce }
#guard (app.linkFlows [unpinned]).toOption.isNone

-- Reuse an ordinary catalog query with a projected row as its parameters.
private def items := relation {
  from sample in demandSamples select { sku := sample.sku }
}
private def db := catalog [InventoryItem]
private def Sku := shape { sku : text }
private def quantity := relation db fun p : Sku => {
  from item in InventoryItem where item.sku == p.sku
  select { available := item.available }
}
private def version (start : Nat) (stop : Option Nat) (recorded : Nat) (qty : Int) : Version db :=
  ⟨start, stop, recorded, ⟨([("SKU", app.partition, qty, ()), ("SKU", "other", 100, ())], ())⟩⟩
private def initial := version 5 none 6 30
private def correction := version 5 none 9 20
private def versions := [version 0 (some 5) 7 40, initial, correction]

private def available (p : Occurrence) (vs : List (Version db)) := do
  let row ← (items.observe scope app.partition p).toOption.join
  (row.queryAt quantity vs).toOption

#guard available first [initial] == some [(30, ())]
#guard available first versions == some [(30, ())]
#guard available first versions.reverse == some [(30, ())]
#guard available late versions == some [(20, ())]
#guard available late [initial, initial, correction] == some [(20, ())]
#guard available (fact "x" first.time 5 "absent") versions == some []
private def fails (vs : List (Version db)) (expected : LookupError) :=
  match first.time.snapshotAt vs with
  | .error e => e == expected
  | _ => false
#guard fails [correction] .missing
#guard fails [version 5 (some 5) 8 1] .missing
#guard fails [version 5 (some 4) 8 1] .invalidInterval
#guard fails [initial, version 3 none 6 100] .ambiguous

-- Workflow inputs must match exactly and command keys cannot read hidden columns.
example : True := by
  fail_if_success
    have _ := flow "bad/shape" 1 from demandSamples to replenish
      requires { delivery := .atLeastOnce }
  fail_if_success
    have _ := flow "bad/key" 1 from bulkOnly as b
      to recordDemand(b.sku) { units := 1, bulk := b.large }
      requires { delivery := .atLeastOnce }
  trivial

end TemporalChecks
