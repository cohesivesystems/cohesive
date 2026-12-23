import Examples.Proofs.Cutover
import Cohesive.Relations.PageSource

/-! Independent adapter artifacts and deployments consumed by the Rust conformance test. -/
open Cohesive.Infra Picking

#eval show IO Unit from do
  exportKeyed allEligible
  exportKeyed ranked
  (worker Remainder.deployment).exportVerified
  (served (extend Remainder.deployment)).exportVerified
  exportPage (extend Remainder.deployment).application "picks"
  (cutover (extend Remainder.deployment)).exportVerified
