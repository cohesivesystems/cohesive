import Examples.Availability
import Cohesive.Syntax.Expression

open Cohesive
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax

namespace Fulfillment

/-- A caller chooses an order and the minimum total units required per SKU.
Partition scope comes separately from the trusted invocation. -/
def DemandFilter := shape { orderId : text, minimum : integer }

/-- Historical availability retains released lines. Active demand excludes them. -/
def activeLines := relation sources fun p : DemandFilter => {
  from r in Reservation
  where r.orderId == p.orderId && r.released == false
  select { orderId := r.orderId, sku := r.sku, quantity := r.quantity }
}

/-- Combine every active occurrence, then apply the minimum to the group total. -/
def activeDemand := relation sources fun p : DemandFilter => {
  from r of activeLines
  groupBy { orderId := r.orderId, sku := r.sku } into g
  aggregate {
    orderId := g.orderId, sku := g.sku,
    units := sum(r.quantity), reservations := count()
  }
  having d => p.minimum <= d.units
}

/-- The same key domain as active demand, without computing its measures. -/
def demandKeys := relation sources fun p : DemandFilter => {
  from r of activeLines
  groupBy { orderId := r.orderId, sku := r.sku } into g
  aggregate { orderId := g.orderId, sku := g.sku }
}

/-- A global aggregate always returns one record, including for a missing SKU. -/
def skuTotals := relation sources fun key : (shape { orderId : text, sku : text }) => {
  from r in Reservation
  where r.orderId == key.orderId && r.sku == key.sku && r.released == false
  aggregate { units := sum(r.quantity), reservations := count() }
}

/-- Correlate by both key components. Each child receives its own typed arguments. -/
def correlatedTotals := relation sources fun p : DemandFilter => {
  from k of demandKeys
  with totals := scalar skuTotals { sku := k.sku, orderId := k.orderId }
  select { orderId := k.orderId, sku := k.sku,
           units := k.totals.units, reservations := k.totals.reservations }
}

/-- The same threshold as the grouped formulation, applied after the child query. -/
def correlatedDemand := relation sources fun p : DemandFilter => {
  from d of correlatedTotals
  where p.minimum <= d.units
  select { orderId := d.orderId, sku := d.sku, units := d.units, reservations := d.reservations }
}

/-- An existing order can have an empty collection. A missing order produces no row. -/
def orderDemand := relation sources fun p : DemandFilter => {
  from o in Order where o.id == p.orderId
  with demand := collect activeDemand { orderId := o.id, minimum := p.minimum }
  select { id := o.id, demand := o.demand }
}

/-- Group demand before joining to stock. Missing inventory keeps the group.
Only a matched pair can produce a coverage decision. -/
def demandWithStock := relation sources fun p : DemandFilter => {
  from d of activeDemand
  leftJoin i in InventoryItem on d.sku == i.sku
  select { orderId := d.orderId, sku := d.sku, units := d.units, reservations := d.reservations }
  optional stock { available := i.available, covered := d.units <= i.available }
}

/-- Compose the join as a correlated child, keeping orders with no demand. -/
def orderCoverage := relation sources fun p : DemandFilter => {
  from o in Order where o.id == p.orderId
  with lines := collect demandWithStock { orderId := o.id, minimum := p.minimum }
  select { id := o.id, lines := o.lines }
}

/-- Retain both ordered values of the last row returned for this order. -/
def ReservationSeek := shape { orderId : text, afterQuantity : integer, afterId : text }

/-- Keep column aliases independent of physical names and filter out releases. -/
def scopedLines := relation sources fun p : ReservationSeek => {
  from r in Reservation where r.orderId == p.orderId && r.released == false
  select { line := r.id, units := r.quantity, released := r.released }
}

/-- Continue with lower quantities or greater line IDs at equal quantity. -/
def seekLines := scopedLines.page {
  orderBy := [
    .number (path% units) .desc (some (path% afterQuantity)),
    .string (path% line) .asc (some (path% afterId))]
  limit := 2
}

/-- The optional stock lookup must preserve the identity of each reservation. -/
def linesWithStock := relation sources fun p : ReservationSeek => {
  from r in Reservation where r.orderId == p.orderId && r.released == false
  leftJoin i in InventoryItem on r.sku == i.sku
  select { line := r.id, units := r.quantity, sku := r.sku }
  optional stock { available := i.available }
}

/-- Continue the reservation order with stock attached to each selected line. -/
def seekStockLines := linesWithStock.page {
  orderBy := [
    .number (path% units) .desc (some (path% afterQuantity)),
    .string (path% line) .asc (some (path% afterId))]
  limit := 2
}

/-- Rank the aggregate result using the complete varying group key for ties. -/
def DemandSeek := shape { orderId : text, minimum : integer, afterUnits : integer, afterSku : text }

/-- Filter active reservations before grouping, then test the demand threshold. -/
def rankedDemand := relation sources fun p : DemandSeek => {
  from r in Reservation where r.orderId == p.orderId && r.released == false
  groupBy { orderId := r.orderId, sku := r.sku } into g
  aggregate { product := g.sku, total := sum(r.quantity) }
  having d => p.minimum <= d.total
}

/-- A stable page of totals even if many SKUs have equal demand. -/
def seekDemand := rankedDemand.page {
  orderBy := [
    .number (path% total) .desc (some (path% afterUnits)),
    .string (path% product) .asc (some (path% afterSku))]
  limit := 2
}

end Fulfillment
