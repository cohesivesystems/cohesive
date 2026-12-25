import Examples.Benchmark

-- Export the same application independently of a deployment.
def main : IO Unit := Benchmark.service.exportVerified
