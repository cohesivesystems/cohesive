import Examples.Shared.Saga

def main : IO Unit :=
  (Cohesive.Infra.realize Benchmark.sagaService Benchmark.sagaInfra).exportVerified
