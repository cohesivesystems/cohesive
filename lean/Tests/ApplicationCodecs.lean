import Examples.Proofs.PortableApplication

/-! Exercise real verified publication with both protocols, distinct
response projections, a private compensation and an embedded query. -/
open Cohesive.Portable PortableApplicationTests
open Lean (Json)

/-- Include the exact bytes so Rust can verify embedded query and frame pins. -/
private def vector (app : Application) : IO Json := do
  let payload ← app.verifiedPayload
  let model ← IO.ofExcept (payload.getObjVal? "model")
  unless model == (← app.verifiedModel) do
    throw (IO.userError "publication profiles disagree")
  return .str payload.compress

#eval do
  IO.println (Json.mkObj [("store", ← vector store), ("protocols", ← vector protocols),
    ("queryOnly", ← vector queryOnly)]).compress
