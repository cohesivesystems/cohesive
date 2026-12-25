import Examples.Shared.LocalInfra

/-! Use Lean's Mapping.apply and MultiEnrichment.apply as an oracle for the native import path.
The host inserts scope and validates addresses after computing these fields. -/
open Cohesive Cohesive.Storage Benchmark
open scoped Cohesive.RelationSyntax

private abbrev SaleKey := shape { number : text }
private abbrev Sale := shape { key : object SaleKey }
private abbrev Count := shape { code : text, counted : integer, incoming : integer, held : integer }
private abbrev Total := shape { code : text, total : integer, held : integer }
private def Marker := enum "test/marker" 1 { closed => "C", active => "A" }
private abbrev Rate := shape { code : text, extra : integer }
private abbrev Sources := shape { sales : collection Sale, rates : collection Rate }
private abbrev Line := shape {
  lineId : text, number : text, code : text, units : integer,
  marker : enumeration Marker, adjustment : integer }

private def sale : Mapping Sale (importShape Order) := mapping {
  id := source.key.number, status := .draft }

private def subtotal : Mapping Count Total := mapping {
  code := source.code, total := source.counted + source.incoming, held := source.held }

private def available : Mapping Total (importShape InventoryItem) := mapping {
  sku := source.code, available := source.total - source.held }

private def line : MultiEnrichment Line Sources (importShape Reservation) := enrichment {
  select {
    id := source.lineId,
    orderId := lookup from sales on source.number == lookup.key.number
      expect exactlyOne select lookup.key.number,
    sku := source.code,
    quantity := lookup from rates on lookup.code == source.code
      expect atMostOne select source.units + lookup.extra otherwise source.units,
    released := source.marker == .closed || 0 <= source.adjustment + 1
  }
}

-- This declaration reads sales twice (as a root and as a relation).
-- Rates is a lookup-only array. The emitted catalog contains just the two
-- dependencies of the line projection, in declaration order.
private def document := dataImport {
  sources {
    sales : collection Sale, counts : collection Count,
    lines : collection Line, rates : collection Rate
  }
  seed Reservation from lines as item {
    id := item.lineId
    orderId := lookup s in sales where item.number == s.key.number
      expect exactlyOne select s.key.number
    sku := item.code
    quantity := lookup r in rates where r.code == item.code
      expect atMostOne select item.units + r.extra otherwise item.units
    released := item.marker == .closed || 0 <= item.adjustment + 1
  }
  seed Order from sales as s { id := s.key.number, status := .draft }
  seed InventoryItem from counts as c {
    sku := c.code
    available := c.counted + c.incoming - c.held
  }
}

private def rows (m : Mapping s t) (inputs : List (Record s)) :=
  (inputs.map (encode s), inputs.map fun r => encode t (m.apply r))

#eval do
  let counts := subtotal.compose available
  let plans ← IO.ofExcept (planImports service document)
  let named ← IO.ofExcept (planImports service [
    seedWith "lines" Reservation line,
    seedFrom "sales" Order sale,
    seedFrom "counts" InventoryItem counts])
  unless Lean.toJson plans == Lean.toJson named do
    throw (IO.userError "dataImport changed the import contract")
  -- Fusing a copy with the nested path must retain the same deployment pin.
  let composed ← IO.ofExcept (planImports service [
    seedFrom "sales" Order ((Mapping.identity Sale).compose sale),
    seedFrom "counts" InventoryItem counts, seedWith "lines" Reservation line])
  unless Lean.toJson plans == Lean.toJson composed do
    throw (IO.userError "composed nested path changed the import contract")
  let keys : List (Record Sale) := [(("O", ()), ())]
  let rates : List (Record Rate) := [("X", 2, ())]
  let (sales, orders) := rows sale keys
  let (stock, inventory) := rows counts [("X", 7, 3, 4, ()), ("Y", 8, 0, 8, ())]
  let lines : List (Record Line) := [
    ("L1", "O", "X", 1, Marker.member "closed", Int64.maxValue.toInt, ()),
    ("L2", "O", "Y", 3, Marker.member "active", -2, ())]
  let .error (0, "orderId", .missing) := line.applyAll ([], rates, ()) lines
    | throw (IO.userError "expected a missing required order")
  let .error (0, "quantity", .ambiguous) := line.applyAll (keys, rates ++ rates, ()) lines
    | throw (IO.userError "expected ambiguous rates despite the fallback")
  let .ok results := line.applyAll (keys, rates, ()) lines | throw (IO.userError "unexpected lookup failure")
  let reservations := results.map (encode (importShape Reservation))
  let input := Lean.Json.mkObj [
    ("rates", Lean.toJson (rates.map (encode Rate))),
    ("sales", Lean.toJson sales), ("counts", Lean.toJson stock), ("lines", Lean.toJson (lines.map (encode Line)))]
  IO.println (Lean.toJson (plans, input, orders ++ inventory ++ reservations)).compress
