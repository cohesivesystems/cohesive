import Examples.Proofs.Demand
import Cohesive.Portable.RuntimeWire
import Cohesive.Syntax.Workflow

open Cohesive Fulfillment
open Lean (Json toJson)
open scoped Cohesive.RelationSyntax

-- Each suite emits the unmodified model once. Only the separate oracle stream
-- contains inputs and expected values. Neither crosses the artifact boundary.
-- Snapshot requests contain the source bags. A live query accepts only
-- the arguments. In either mode a named failure replaces the entire bag,
-- even if a preceding parent already produced rows. Preserve the original
-- source location below because the artifact digest includes provenance.
private def suite (id : String) (q : Catalog.Plan sources a r)
    (inputs : List (String × sources.Snapshot × Record a)) : IO Unit := do
  let model ← IO.ofExcept (q.lowerQuery id 1 location%)
  let cases := inputs.map fun (partition, snapshot, args) =>
    let request := Portable.Wire.Runtime.Snapshot.mk (encode a args) (encode sources.snapshotShape snapshot.rows)
    let expected : Portable.Wire.Runtime.QueryResult Json := match q.eval snapshot partition args with
      | .ok rows => .rows (rows.map (encode r))
      | .error e => .error (.semantic e)
    Json.mkObj [("partition", .str partition), ("request", toJson request), ("expected", toJson expected)]
  IO.println (Json.mkObj [("model", .str model.compress), ("cases", toJson cases)]).compress

private def matrix : List (String × sources.Snapshot × Record DemandFilter) :=
  ["west", "east"].flatMap fun part =>
    ["A", "B", "C", "D"].flatMap fun id =>
      (List.range 11).map fun minimum => (part, withItems, id, Int.ofNat minimum, ())

private def orders := relation sources fun p : DemandFilter => {
  from o in Order where o.status == .draft && o.id == p.orderId
  select { id := o.id, status := o.status, next := p.minimum + 1 }
}

-- Exercise enum wire values and flag parameters alongside signed thresholds
-- and quoted text. No SQL-specific parameter conversions in the model.
private def selectedOrders := relation sources fun p :
    (shape { id : text, status : enumeration OrderStatus, keep : flag }) => {
  from o in Order where o.id == p.id && o.status == p.status && p.keep
  groupBy { status := o.status } into g
  aggregate { status := g.status, n := count() }
}

-- A narrower request has no dependency on quantity, released or inventory.
private def reservationIds := relation sources fun p : (shape { id : text }) => {
  from r in Reservation where r.orderId == p.id
  select { reservationId := r.id }
}

-- Retain the SKU partition even though it isn't an output column.
private def counts := relation sources fun p : DemandFilter => {
  from r in Reservation where r.orderId == p.orderId
  groupBy { sku := r.sku } into g
  aggregate { n := count(), released := any(r.released) }
}

-- An empty mean must report its own label, even without a preceding minimum.
private def averageOnly := relation sources fun p : DemandFilter => {
  from r in Reservation where r.orderId == p.orderId
  aggregate { mean := avgFloor(r.quantity) where r.released == false }
}

private def unindexed := relation sources fun _p : DemandFilter => {
  from r in Reservation where r.released == false
  aggregate { n := count() }
}

private def filtered := relation sources fun p : DemandFilter => {
  from r in Reservation where r.orderId == p.orderId
  groupBy { sku := r.sku } into g
  aggregate {
    sku := g.sku, units := sum(r.quantity),
    low := min(r.quantity) where r.released == false,
    mean := avgFloor(r.quantity) where r.released == false
  }
}

-- Join first, then combine every occurrence of the original quantity.
private def rawLines := relation sources fun p : DemandFilter => {
  from r in Reservation where r.orderId == p.orderId && r.released == false
  leftJoin i in InventoryItem on r.sku == i.sku
  select { sku := r.sku, quantity := r.quantity }
  optional stock { available := i.available }
}

private def rawTotals := relation sources fun p : DemandFilter => {
  from line of rawLines
  groupBy { sku := line.sku } into g
  aggregate { sku := g.sku, n := count(), units := sum(line.quantity), mean := avgFloor(line.quantity) }
}

example : rawTotals.eval withItems "west" ("A", 0, ()) =
    .ok [("X", 4, 10, 2, ()), ("Y", 1, 1, 1, ())] := rfl

-- Two inventory matches multiply the contributions of X. An unmatched Y
-- still contributes exactly one occurrence to the downstream aggregate.
private def joinedTotals := relation sources fun p : DemandFilter => {
  from r of demandWithStock
  groupBy { sku := r.sku } into g
  aggregate { sku := g.sku, copies := count(), repeated := sum(r.units), mean := avgFloor(r.units) }
}

private def joinedMax : sources.Snapshot :=
  ⟨((quantities [Int64.maxValue.toInt]).rows.1, withItems.rows.2)⟩

example : joinedTotals.eval withItems "west" ("A", 0, ()) =
    .ok [("X", 2, 10, 5, ()), ("Y", 1, 1, 1, ())] := rfl
example : joinedTotals.eval joinedMax "west" ("A", 0, ()) =
    .error (.overflow "repeated") := rfl

-- Each reservation owns its own scalar result, even for duplicate SKU keys.
private def repeatedTotals := relation sources fun p : DemandFilter => {
  from r in Reservation where r.orderId == p.orderId
  with own := scalar skuTotals { orderId := r.orderId, sku := r.sku }
  select { units := r.own.units, n := r.own.reservations }
}

private def byParent := relation sources fun p : DemandFilter => {
  from r of repeatedTotals
  aggregate { combined := sum(r.units), n := count(), largest := max(r.n) }
}

example : byParent.eval withItems "west" ("A", 0, ()) = .ok [(16, 4, 2, ())] := rfl

-- Compare errors across parents, including an empty scalar before a later overflow.
private def perOrder := relation sources fun p : DemandFilter => {
  from o in Order
  with line := scalar activeDemand { orderId := o.id, minimum := p.minimum }
  select { units := o.line.units }
}

private def failureOrder (first second : String) : sources.Snapshot :=
  ⟨((quantities [Int64.maxValue.toInt, 1]).rows.1, [], [
    (first, "west", OrderStatus.member "draft", ()),
    (second, "west", OrderStatus.member "draft", ())], ())⟩

example : perOrder.eval (failureOrder "C" "A") "west" ("A", 0, ()) =
    .error (.cardinality "line" 0) := rfl
example : perOrder.eval (failureOrder "A" "C") "west" ("A", 0, ()) =
    .error (.overflow "units") := rfl

-- B comes first. Filtering on the final total must never conceal an error.
private def unorderedRows : sources.Snapshot :=
  ⟨([("r", "west", "A", "B", 1, false, ()),
     ("s", "west", "A", "A", 4, false, ()),
     ("t", "west", "A", "B", 5, true, ()),
     ("u", "west", "A", "b", 0, false, ())], [], [], ())⟩

private def competingFailures : sources.Snapshot :=
  ⟨([("r", "west", "A", "Z", 1, true, ()),
     ("s", "west", "A", "A", Int64.maxValue.toInt, false, ()),
     ("t", "west", "A", "A", 1, false, ())], [], [], ())⟩

private def pageLines := relation sources fun _p : DemandFilter => {
  from r in Reservation
  select { id := r.id, quantity := r.quantity }
}

private def firstPage := page pageLines fun row p => {
  orderBy
    row.quantity desc
    row.id asc
  limit 2
}

private def nextPage := page pageLines fun row p => {
  orderBy
    row.quantity desc after p.minimum
    row.id asc after p.orderId
  limit 2
}

private def offsetPage := page pageLines fun row p => {
  orderBy
    row.quantity desc
    row.id asc
  limit 2
  offset 2
}

private def ties : sources.Snapshot :=
  ⟨([("z", "west", "A", "X", 3, false, ()),
     ("", "west", "A", "X", 3, false, ()),
     ("😀", "west", "A", "X", 3, false, ()),
     ("a", "west", "A", "X", 2, false, ())], [], [], ())⟩

#guard (firstPage.eval ties "west" ("", 0, ())).toOption == some [("z", 3, ()), ("😀", 3, ())]
#guard (nextPage.eval ties "west" ("😀", 3, ())).toOption == some [("", 3, ()), ("a", 2, ())]
#guard (offsetPage.eval ties "west" ("", 0, ())).toOption == (nextPage.eval ties "west" ("😀", 3, ())).toOption

-- The boundary splits a tie. Competing rows are out of scope, released
-- or for another order. The physical order differs from the requested one.
private def seekRows : sources.Snapshot :=
  ⟨([("a", "west", "A", "X", 3, false, ()),
     ("B", "west", "A", "X", 3, false, ()),
     ("A", "west", "A", "X", 3, false, ()),
     ("C", "west", "A", "X", 3, true, ()),
     ("D", "west", "B", "X", 3, false, ()),
     ("B", "east", "A", "X", 3, false, ()),
     ("end", "west", "A", "X", Int64.minValue.toInt, false, ()),
     ("top", "west", "A", "X", Int64.maxValue.toInt, false, ())], [], [], ())⟩

#guard (seekLines.eval seekRows "west" ("A", 3, "A", ())).toOption ==
  some [("B", 3, false, ()), ("a", 3, false, ())]

-- The driver contains a tie across SKUs, an absent match, a zero match and
-- competing rows in another partition. Physical order is deliberately unrelated.
private def stockRows : sources.Snapshot :=
  ⟨([("d", "west", "A", "Y", 2, false, ()), ("c", "west", "A", "a", 5, false, ()),
     ("b", "west", "A", "Z", 5, false, ()), ("a", "west", "A", "Y", 3, false, ()),
     ("e", "west", "A", "X", 1, false, ()), ("b", "east", "A", "Z", 5, false, ()),
     ("f", "west", "A", "Y", 99, true, ()), ("g", "west", "B", "Y", 9, false, ())],
    [("Z", "west", 0, ()), ("Z", "east", 8, ()), ("Y", "west", 4, ())], [], ())⟩

private def overfull : sources.Snapshot :=
  ⟨([("r1", "west", "A", "X", 4, false, ()),
     ("r2", "west", "A", "Y", Int64.maxValue.toInt, false, ()),
     ("r3", "west", "A", "Y", 1, false, ())], [], [], ())⟩

private def enrichedDemand := relation sources fun _p : DemandSeek => {
  from d of rankedDemand
  leftJoin i in InventoryItem on d.product == i.sku
  select { sku := d.product, units := d.total }
  optional stock { available := i.available, covered := d.total <= i.available }
}

private def summedLines := relation sources fun _p : ReservationSeek => {
  from l of linesWithStock
  groupBy { sku := l.sku } into g
  aggregate { sku := g.sku, units := sum(l.units), copies := count() }
}

#guard (seekDemand.eval stockRows "west" ("A", 0, 5, "Y", ())).toOption ==
  some [("Z", 5, ()), ("a", 5, ())]
example : seekDemand.eval overfull "west" ("A", 99, 0, "z", ()) =
  .error (.overflow "total") := rfl

-- The reference calculation is independent of the sorted Rust and SQL implementations.
private def priced := relation sources fun _p : DemandFilter => {
  from r in Reservation
  join s in InventoryItem on r.sku == s.sku
  select { id := r.id, sku := r.sku, units := r.quantity, stock := s.available }
  otherwise { id := r.id, sku := r.sku, units := r.quantity, stock := 0 }
}

private def running := windowSum priced fun r => {
  prior := r.units partitionBy [r.sku] orderBy r.units desc r.id asc
}

private def totals := windowSum priced fun r => {
  total := r.units partitionBy [r.sku]
}

private def ambiguous := windowSum priced fun r => {
  prior := r.units partitionBy [r.sku] orderBy r.units desc
}

-- Encounter order differs from UTF-16 ordinal order. A tied tuple is an error.
#guard ((running.eval ties "west" ("", 0, ())).toOption.map (·.map Prod.fst)) == some [0, 6, 3, 9]
#guard (ambiguous.eval ties "west" ("", 0, ())).toOption.isNone
#guard (totals.eval overfull "west" ("", 0, ())).toOption.isNone

def main : IO Unit := do
  let windows : List (String × sources.Snapshot × Record DemandFilter) :=
    [("west", ties, "", 0, ()), ("east", ties, "", 0, ()), ("west", stockRows, "", 0, ()),
     ("west", overfull, "", 0, ()), ("east", stockRows, "", 0, ())]
  suite "strictPrefix" running windows
  suite "partitionSum" totals windows
  suite "ambiguousPrefix" ambiguous windows
  let lines : List (String × sources.Snapshot × Record ReservationSeek) :=
    [("west", stockRows, "A", 6, "", ()), ("west", stockRows, "A", 5, "b", ()),
     ("west", stockRows, "A", 5, "c", ()), ("west", stockRows, "A", 1, "e", ()),
     ("east", stockRows, "A", 7, "", ()), ("west", stockRows, "missing", 6, "", ())]
  suite "fulfillment/stock-page" seekStockLines lines
  suite "stockFirst" (page linesWithStock fun row p => {
      orderBy
        row.units desc
        row.line asc
      limit 2
    }) lines
  suite "sumAfterJoin" (page summedLines fun row p => {
      orderBy
        row.units desc after p.afterQuantity
        row.sku asc after p.afterId
      limit 2
    })
    (lines.concat ("west", withItems, "A", 11, "", ()) |>.concat ("west", joinedMax, "A", 0, "", ()))
  let totals : List (String × sources.Snapshot × Record DemandSeek) :=
    [("west", stockRows, "A", 0, 6, "", ()), ("west", stockRows, "A", 0, 5, "Y", ()),
     ("west", stockRows, "A", 0, 5, "Z", ()), ("west", stockRows, "A", 5, 5, "a", ()),
     ("west", stockRows, "A", 0, 1, "X", ()), ("east", stockRows, "A", 0, 6, "", ()),
     ("west", stockRows, "missing", 0, 7, "", ()), ("west", overfull, "A", 99, 0, "z", ())]
  suite "fulfillment/demand-page" seekDemand totals
  suite "demandFirst" (page rankedDemand fun row p => {
      orderBy
        row.total desc
        row.product asc
      limit 2
    }) totals
  suite "joinAfterSum" (page enrichedDemand fun row p => {
      orderBy
        row.units desc after p.afterUnits
        row.sku asc after p.afterSku
      limit 2
    }) totals
  suite "untiedDemand" (page rankedDemand fun row p => {
      orderBy
        row.total asc
      limit 1
    }) totals
  let seeks : List (String × sources.Snapshot × Record ReservationSeek) :=
    [("west", seekRows, "A", 3, "A", ()), ("west", seekRows, "A", 3, "B", ()),
     ("west", seekRows, "A", 3, "Z", ()), ("west", seekRows, "A", 3, "a", ()),
     ("west", seekRows, "A", Int64.maxValue.toInt, "", ()),
     ("west", seekRows, "A", Int64.minValue.toInt, "end", ()),
     ("east", seekRows, "A", 3, "A", ()), ("west", seekRows, "absent", 1, "'", ())]
  suite "fulfillment/reservation-page" seekLines seeks
  suite "startLines" (page scopedLines fun row p => {
      orderBy
        row.units desc
        row.line asc
      limit 2
    }) seeks
  suite "skipLines" (page scopedLines fun row p => {
      orderBy
        row.units desc
        row.line asc
      limit 2
      offset 2
    }) seeks
  suite "ascendingLines" (page scopedLines fun row p => {
      orderBy
        row.units asc after p.afterQuantity
        row.line asc after p.afterId
      limit 2
    }) seeks
  suite "byLine" (page scopedLines fun row p => {
      orderBy
        row.line desc after p.afterId
      limit 2
    }) seeks
  let pages : List (String × sources.Snapshot × Record DemandFilter) :=
    [("west", ties, "😀", 3, ()), ("west", ties, "a", 2, ()), ("west", ties, "y", 3, ()),
     ("west", ties, "b", 9, ()), ("east", ties, "z", 3, ()), ("west", fixture, "r2", 4, ())]
  suite "firstPage" firstPage pages
  suite "nextPage" nextPage pages
  suite "offsetPage" offsetPage pages
  suite "tiedPage" (page pageLines fun row p => {
      orderBy
        row.quantity asc
      limit 1
    }) pages
  suite "pagedGroups" (page activeDemand fun row p => {
      orderBy
        row.sku asc
      limit 2
    }) matrix
  let edge : List (String × sources.Snapshot × Record DemandFilter) :=
    [[Int64.maxValue.toInt, 1, -1], [Int64.maxValue.toInt, 1],
     [Int64.minValue.toInt, -1], [-2, 1], [], [3, 3, 3]].map fun ns =>
       ("west", quantities ns, "A", 0, ())
  let boundary : List (String × sources.Snapshot × Record DemandFilter) :=
    let lo := Int64.minValue.toInt
    let hi := Int64.maxValue.toInt
    let b : Int := 4294967296
    [[lo, lo], [hi, hi], [lo, hi], [hi, lo, lo], [lo, -1, 1], [hi, 1, -1],
     [lo, -1], [lo, b-1, -b], [hi, 1-b, b], [hi, hi-1], [hi, lo, -1],
     [-b, -b+1, b-1], [b-1, b+1, -1], [-1, -2], [0]].map fun ns =>
       ("west", quantities ns, "A", lo, ())
  let special : List (String × sources.Snapshot × Record DemandFilter) :=
    [("west", unorderedRows, "A", (0 : Int), ()), ("west", competingFailures, "A", (3 : Int), ())]
  let cases := matrix ++ edge ++ boundary ++ special
  suite "active" activeDemand cases
  suite "counts" counts cases
  suite "filtered" filtered cases
  suite "mean" averageOnly cases
  suite "unindexed" unindexed [("west", fixture, "A", 0, ())]
  suite "correlated" correlatedDemand cases
  suite "rawTotals" rawTotals cases
  suite "joinedTotals" joinedTotals (cases.concat ("west", joinedMax, "A", 0, ()))
  suite "byParent" byParent cases
  suite "repeated" repeatedTotals cases
  suite "perOrder" perOrder [("west", failureOrder "A" "C", "A", 0, ()),
    ("west", failureOrder "C" "A", "A", 0, ())]
  suite "fulfillment/order-coverage" orderCoverage matrix
  suite "joined" demandWithStock matrix
  suite "global" skuTotals [("west", fixture, "A", "X", ()), ("east", fixture, "C", "X", ())]
  let byOrder := ["west", "east"].flatMap fun part =>
    ["A", "B", "C"].map fun id => (part, withItems, id, ())
  suite "historical" availability.plan byOrder
  suite "reservationIds" reservationIds byOrder
  suite "stats" stats cases
  suite "spread" spread cases
  suite "exists" hasDemand matrix
  suite "scalar" singleSku matrix
  suite "joinSingle" joinSingle matrix
  suite "lineCount" lineCount matrix
  suite "report" report matrix
  suite "orders" orders matrix
  suite "selectedOrders" selectedOrders [
    ("west", withItems, "A", OrderStatus.member "draft", true, ()),
    ("west", withItems, "A", OrderStatus.member "draft", false, ()),
    ("west", withItems, "A", OrderStatus.member "submitted", true, ()),
    ("west", withItems, "O'Brien", OrderStatus.member "draft", true, ())]
