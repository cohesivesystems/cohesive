import Cohesive.IndexAdvice
import Examples.Remainder
import Examples.Shared.MixedInfra

/-! The same application with an undeclared path, and one otherwise
selective query whose execution changes when stock moves to Cosmos. -/
open Cohesive Cohesive.Portable Cohesive.Infra
open scoped Cohesive.RelationSyntax

private def baseline := realize Remainder.service { Remainder.deployment.infrastructure with
  placements := [] }

private def bySku := catalog [Reservation, InventoryItem]

private def StockKey := shape { sku : text }

private def available := relation bySku fun p : StockKey => {
  from i in InventoryItem where i.sku == p.sku
  select { available := i.available }
}

private def matchesSku := relation bySku fun p : StockKey => {
  from r in Reservation where r.sku == p.sku
  with stock := scalar available { sku := r.sku }
  select { id := r.id, available := r.stock.available }
}

private def lineCatalog := catalog [Reservation]
private def byScope := relation lineCatalog fun p : Benchmark.Key => {
  from r in Reservation where r.partition == p.orderId
  select { id := r.id }
}

private def stockQuery := CatalogQuery.mk "test/stock" 3 location% matchesSku
private def scopeQuery := CatalogQuery.mk "test/scope" 1 location% byScope

private def byOrder := relation lineCatalog fun p : Benchmark.Key => {
  from r in Reservation where r.orderId == p.orderId
  select { id := r.id }
}

private def orderQuery := CatalogQuery.mk "test/order" 1 location% byOrder

private def service := { Benchmark.service with
  queries := stockQuery :: scopeQuery :: orderQuery :: Benchmark.service.queries }

private def split := { Benchmark.mixedInfra with
  placements := [store InventoryItem Benchmark.stockAccount
    (independent := Realization.independent stockQuery :: Benchmark.independentReads)] }

#eval baseline.exportVerified
#eval (realize service Benchmark.localInfra).exportVerified
#eval (realize service split).exportVerified

-- Compare Rust's full static candidate with the Lean report contract.
#eval IO.println (Lean.toJson ({
  subject := ⟨Reservation.id, Reservation.revision⟩
  field := "orderId"
  textEqualityQueries := [
    ⟨Realization.independent Remainder.balance, Remainder.balance.source⟩,
    ⟨Realization.independent Remainder.reservations, Remainder.reservations.source⟩] } : Storage.IndexRecommendation)).compress
