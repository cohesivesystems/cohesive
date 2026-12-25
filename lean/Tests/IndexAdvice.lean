import Cohesive.IndexAdvice
import Examples.Remainder
import Examples.Shared.MixedInfra

/-! The same application with an undeclared path and two otherwise
selective queries whose execution changes when stock moves to Cosmos. -/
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

-- Pin the exact advisory paths and their source locations for each placement.
#guard stockQuery.source.startsWith "IndexAdvice.lean:"
#guard Benchmark.details.source.startsWith "Benchmark.lean:"

private def usage (q : CatalogQuery db params result) : Storage.IndexUse :=
  ⟨Realization.independent q, q.source⟩

private def recommend (field : String) (queries : List Storage.IndexUse) : Storage.IndexRecommendation :=
  { subject := ⟨Reservation.id, Reservation.revision⟩, field, textEqualityQueries := queries }

#eval IO.println (Lean.toJson [
  [recommend "orderId" [usage Remainder.balance, usage Remainder.reservations]],
  -- The reservation filter survives the local left join. No join key is inferred.
  [recommend "orderId" [usage Benchmark.details, usage orderQuery],
   recommend "sku" [usage stockQuery]],
  -- Both queries involving remote stock need snapshots. The local query remains selective.
  [recommend "orderId" [usage orderQuery]]]).compress
