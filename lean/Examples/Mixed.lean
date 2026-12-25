import Examples.Shared.MixedInfra

open Cohesive.Infra Benchmark

def mixed := realize service mixedInfra

def main : IO Unit := mixed.exportVerified
