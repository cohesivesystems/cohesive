import Examples.OrderQueries
import Examples.Proofs.Demand

/-! Contracts for the logical tree, independent of JSON layout and SQL dialect. -/
open Cohesive Cohesive.Portable Fulfillment
open scoped Cohesive.RelationSyntax
namespace PortableQueryTests

-- The outer order passes one row field and one request field. The child
-- groups demand before joining stock and collects every left occurrence.
private def coveragePlan : IR.Query.Node a r → Bool
  | .project (.bind "lines" _ (.leftJoin "stock" (.filter (.group ..) _) (.scan item)
        (.eq (.field (.left ["sku"])) (.field (.right ["sku"]))) _ _)
      (.cons (k := .scalar .text) (.field (.left ["id"]))
        (.cons (k := .scalar .integer) (.field (.right ["minimum"])) .nil)) .collect) _ =>
    item == ⟨InventoryItem.id, InventoryItem.revision⟩
  | _ => false

private def inspect : Except String Bool := do
  let [q, d, lines] := (← reads.queryDefinitions).toList | return false
  let defn := q.definition
  let standalone ← coverage.lower
  return q.target == ⟨coverage.id, coverage.revision⟩ && q.source == coverage.source &&
    d.target.id == demand.id && lines.target.id == reservations.id &&
    defn.sources.map (·.id) == [Reservation.id, InventoryItem.id, Order.id] &&
    defn.params == DemandFilter && defn.result == orderCoverage.resultShape &&
    coveragePlan defn.plan && defn == standalone.definition &&
    (← IR.Query.Document.toJsonModel q) == (← coverage.plan.lowerQuery coverage.id coverage.revision coverage.source)

#guard inspect.toOption == some true

-- A use site can move. Only the registered declaration supplies provenance.
private def endpoint (q : CatalogQuery db p r) : Application :=
  { reads with apis := [{ endpoints := [.query "coverage" "/orders/coverage" q] }] }

private def moved := { coverage with source := "Moved.lean:12" }
#guard ((endpoint moved).queryDefinitions.map fun docs =>
  docs[0]?.map (·.source) == some coverage.source).toOption == some true

private def fails (reason : String) : Except String α → Bool
  | .error err => err.contains reason
  | .ok _ => false

-- Keep both public shapes, the name and the revision fixed. Only the
-- correlated child arguments change, below the outer projection.
private def otherCoverage := relation sources fun p : DemandFilter => {
  from o in Order where o.id == p.orderId
  with lines := collect demandWithStock { orderId := o.id, minimum := 0 }
  select { id := o.id, lines := o.lines }
}

#guard fails "conflicting definition" (endpoint { coverage with plan := otherCoverage }).checkLinks
#guard fails "stale target" (endpoint { coverage with revision := 2 }).checkLinks

private def model (q : Catalog.Plan db a r) :=
  IR.Query.lower q "queries/test" 1 "Query.lean:12"

private def equivalent (p : Catalog.Plan db a r) (q : Catalog.Plan db a r) : Bool :=
  (do
    let left ← model p
    let right ← model q
    return left.definition == right.definition : Except String Bool).toOption == some true

private def totals := relation sources fun p : DemandFilter => {
  from r of activeLines
  groupBy { orderId := r.orderId, sku := r.sku } into g
  aggregate {
    orderId := g.orderId, sku := g.sku,
    units := max(r.quantity), reservations := count()
  }
  having d => p.minimum <= d.units
}

#guard equivalent activeDemand activeDemand
#guard (model totals).isOk && !equivalent activeDemand totals
#guard equivalent stats stats && equivalent spread spread
#guard equivalent hasDemand hasDemand && equivalent correlatedTotals correlatedTotals

-- Ignoring the child result still observes scalar cardinality failures.
private def discarded (mode : Catalog.Observe Order.schema.shape k) :
    Catalog.Plan sources .nil .nil :=
  .project (.bind "child" (.scan Reservation) (.scan Order) .nil mode) .nil

#guard (model (discarded .scalar)).isOk && (model (discarded .collect)).isOk &&
  !equivalent (discarded .scalar) (discarded .collect)

private def dotted := Shape.field "a.b" text .nil
private def labels : Catalog.Plan sources .nil dotted :=
  .project (.project (out := dotted) (.scan Order) (.cons (.left .here) .nil))
    (.cons (.left .here) .nil)

private def keptLabel : IR.Query.Node a r → Bool
  | .project _ (.cons (k := .scalar .text) (.field (.left ["a.b"])) .nil) => true
  | _ => false

#guard ((model labels).map fun d => keptLabel d.definition.plan).toOption == some true

-- An unused intermediate still needs to be executable in Rust.
private def repeated := Shape.field "x" integer (.field "x" integer .nil)
private def duplicate : Catalog.Plan sources .nil repeated :=
  .project (.scan Reservation) (.cons (.lit 1) (.cons (.lit 2) .nil))
private def hidden : Catalog.Plan sources .nil .nil := .project duplicate .nil
#guard fails "duplicate field" (model hidden)

private def huge : Catalog.Plan sources .nil (.field "number" integer .nil) :=
  .project (.scan Reservation) (.cons (.lit (2^63)) .nil)
#guard fails "Query.lean:12: queries/test: number: integer literal" (model huge)

private def unusedNested := Shape.field "nested" (.object .nil) .nil
private def child : Catalog.Plan sources unusedNested Order.schema.shape := .scan Order
private def nestedArgs : Catalog.Plan sources .nil (.field "found" flag Order.schema.shape) :=
  .bind "found" (.scan Order) child (.cons (.lit ()) .nil) .existsRow
#guard fails "unsupported object field" (model nestedArgs)

-- This enum only occurs in a predicate. It must survive separate export
-- even though neither the scan nor the request exposes an enum field.
private def stockOnly := catalog [InventoryItem]
private def literalOnly : Catalog.Plan stockOnly .nil InventoryItem.schema.shape :=
  .filter (.scan InventoryItem)
    (.eq (k := .enumeration OrderStatus) (.lit (OrderStatus.member "draft")) (.lit (OrderStatus.member "draft")))

#guard (do
  let doc ← model literalOnly
  let json ← IR.Query.Document.toJsonModel doc
  let enums ← json.getObjVal? "enums"
  return doc.definition.enums[OrderStatus.id]? == some OrderStatus &&
    (← enums.getArr?).size == 1 : Except String Bool).toOption == some true

example : True := by
  fail_if_success
    let _ : IR.Query.Column (.optional .nil) := (.lit true : IR.Query.Term .flag)
  fail_if_success
    let _ : IR.Query.Measure integer := .sum (.lit (k := .text) "bad")
  fail_if_success
    let _ : IR.Query.Key (.collection .nil) := .scalar (.lit (k := .integer) 1)
  fail_if_success
    let _ : IR.Query.Node .nil (.field "child" flag .nil) :=
      .bind "child" (.scan ⟨"a", 1⟩) (.scan ⟨"b", 1⟩) .nil .collect
  trivial

end PortableQueryTests
