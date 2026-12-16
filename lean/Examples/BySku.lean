import Examples.Shared.MixedInfra

open scoped Cohesive.ExpressionSyntax

def main : IO Unit :=
  (Benchmark.partitioned "fulfillment/by-sku" (.field (path% sku))).exportVerified
