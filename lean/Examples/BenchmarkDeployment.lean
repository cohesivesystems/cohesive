import Examples.Shared.LocalInfra

namespace Benchmark
open Cohesive.Infra

open Cohesive.Storage
open scoped Cohesive.ExpressionSyntax

private def checkImports (xs : List Import) : Bool :=
  (planImports service xs).toOption.isSome

#guard checkImports []
#guard checkImports localInfra.imports
#guard checkImports (seedFrom "sales" Order [.fromKey (path% id) "number"] :: localInfra.imports.drop 1)
#guard !checkImports (localInfra.imports.drop 1)
#guard !checkImports (seedFrom "inventory" Order :: localInfra.imports.drop 1)
#guard !checkImports (seedFrom "sales" Order [.fromKey (path% id) "status"] :: localInfra.imports.drop 1)
#guard !checkImports (seedFrom "sales" Order [.set (path% id) "fixed"] :: localInfra.imports.drop 1)
#guard !checkImports (seedFrom "sales" Order [.fromKey (path% partition) "scope"] :: localInfra.imports.drop 1)

def deployment := realize service localInfra

#guard deployment.diagnostics.isEmpty
#guard (realize service { localInfra with
  resources := [.postgres { database with durability := .asynchronous }]
  entities := .exclusiveTurns
  processes := .postgres database
  admission := { capacity := 0 } }).diagnostics ==
  [.durabilityConflict, .exclusiveTurnsUnavailable, .schedulerUnavailable,
   .invalidCapacity]

end Benchmark

def main : IO Unit := Benchmark.deployment.exportVerified
