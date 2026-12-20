import Examples.Shared.MixedInfra

open scoped Cohesive.ExpressionSyntax

def main : IO Unit :=
  (Benchmark.partitioned "fulfillment/by-scope-sku"
    (.pair (.field (path% partition)) (.field (path% sku)))).exportVerified
