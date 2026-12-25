import Examples.Shared.MixedInfra

open scoped Cohesive.ExpressionSyntax

def main : IO Unit :=
  (Benchmark.partitioned "fulfillment/by-scope-sku"
    (fun item => { scope := item.partition, sku := item.sku })).exportVerified
