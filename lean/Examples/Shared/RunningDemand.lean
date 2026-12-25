import Examples.Shared.StockEvents
import Cohesive.Syntax.RelationalFlow

/-! Classify cumulative demand independently for each SKU. -/
namespace Restock
open Cohesive Cohesive.Portable Benchmark
open scoped Cohesive.ExpressionSyntax Cohesive.RelationSyntax

/-- The last SKU and accumulated quantity form one private checkpoint. -/
def Totals := shape { sku : text, units : integer }

/-- Emit only once the running quantity reaches ten units, then on each
subsequent reservation. Small reservations still contribute to the total. -/
def runningDemand := stateful "restock/running-demand" 1 StockReserved.fields Totals
  (path% sku)
  row{ sku := "", units := 0 }
  (step% { sku := input.sku, units := state.units + input.quantity })
  (relation fun total : Totals => {
    where 10 <= total.units
    select { sku := total.sku, units := total.units, bulk := true }
  })

end Restock
