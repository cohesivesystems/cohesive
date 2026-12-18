import Examples.Remainder

/-! Rank eligible tickets from three live warehouse inputs and the existing
order ledger. No allocation takes place during this read. -/
namespace Picking
open Cohesive Cohesive.Portable Cohesive.Infra Remainder
open scoped Cohesive.Entity Cohesive.ExpressionSyntax Cohesive.RelationSyntax

def Assignment := entitySchema "warehouse/assignment" 1 {
  key : text, partition : text, order_id : text, location : text, priority : integer
} identifiedBy key partitionedBy partition

def Line := entitySchema "warehouse/line" 1 {
  key : text, partition : text, id : text, order_id : text, sku : text, quantity : integer
} identifiedBy key partitionedBy partition

def Stock := entitySchema "warehouse/stock" 1 {
  key : text, partition : text, location : text, sku : text, units : integer
} identifiedBy key partitionedBy partition

def tables := [
  readTable Assignment "picking_assignment" [path% order_id],
  readTable Line "picking_line" [path% id],
  readTable Stock "picking_stock" [path% location, path% sku]]

def db := catalog [Assignment, Purchase, Line, Stock]
def Site := shape { location : text }
def Ticket := shape { location : text, orderId : text }
def Need := shape { location : text, sku : text, quantity : integer }

def enough := relation db fun p : Need => {
  from s in Stock where s.location == p.location && s.sku == p.sku && p.quantity <= s.units
  select { sku := s.sku }
}

def demand := relation db fun p : Ticket => {
  from l in Line where l.order_id == p.orderId
  groupBy { sku := l.sku } into g
  aggregate { sku := g.sku, quantity := sum(l.quantity) }
}

-- Test the whole group. Missing stock leaves a failed group in the total.
def totals := relation db fun p : Ticket => {
  from d of demand
  with covered := exists enough { location := p.location, sku := d.sku, quantity := d.quantity }
  aggregate { units := sum(d.quantity), covered := all(d.covered) }
}

def checked := relation db fun p : Ticket => {
  from o in Purchase where o.id == p.orderId && o.status == .packed &&
    1 <= o.remaining && (o.held == false || o.remaining <= o.released)
  with ticket := scalar totals { location := p.location, orderId := o.id }
  select { remaining := o.remaining, units := o.ticket.units, covered := o.ticket.covered }
}

def ready := relation db fun p : Ticket => {
  from t of checked where t.covered && t.units == t.remaining
  select { units := t.units }
}

def candidates := relation db fun p : Site => {
  from a in Assignment where a.location == p.location
  with eligible := exists ready { orderId := a.order_id, location := a.location }
  select { orderId := a.order_id, priority := a.priority, eligible := a.eligible }
}

def eligible := relation db fun p : Site => {
  from a of candidates where a.eligible
  select { orderId := a.orderId, priority := a.priority }
}

-- One root per request, even for unknown locations.
def site := relation db fun p : Site => {
  from a in Assignment where a.location == p.location
  aggregate { assignments := count() }
}

def result := relation db fun p : Site => {
  from s of site
  with picks := collect eligible { location := p.location }
  select { picks := s.picks }
}

def pickList := CatalogQuery.mk "warehouse/pick-list" 1 location% result

def page : OrderedView pickList := {
  collection := path% picks
  descending? := some (path% priority)
  orderBy := path% orderId
  take? := some 50
  columns := projection fun row => { orderId := row.orderId priority := row.priority }
}

def extend (base : Deployment) : Deployment :=
  realize { base.application with
    queries := pickList :: base.application.queries
    apis := { name := "warehouse", endpoints := [
      .get "picks" "/locations/{id}/pick-list" (.view page) ] } :: base.application.apis }
    { base.infrastructure with readTables? := some tables }

end Picking
