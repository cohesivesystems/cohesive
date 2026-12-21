import Examples.Shared.StockEvents
import Cohesive.Syntax.RelationalFlow

namespace Restock
open Cohesive Cohesive.Portable Benchmark
open scoped Cohesive.RelationSyntax Cohesive.ExpressionSyntax

/-- Exclude a non-stock SKU and compute a reusable demand classification. -/
def classifyDemand := relation fun fact : StockReserved.fields => {
  where (fact.sku == "NONSTOCK") == false
  select { sku := fact.sku, units := fact.quantity, bulk := 10 <= fact.quantity }
}

/-- Independently versioned pure operator. No stream, sink or channel is needed to run it. -/
def classifier := computation "restock/classify" 1 classifyDemand

end Restock
