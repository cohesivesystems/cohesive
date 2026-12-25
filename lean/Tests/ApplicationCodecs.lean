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

-- Bind the same command in three ways. Two transports share its native
-- result, while projecting a commit and disclosing a decision are distinct.
private def offered : Cohesive.Portable.Service where
  id := "store/orders"
  revision := 2
  operations := [
    .invoke "summary" orderSummary,
    Service.action "receipt" submit orderSummary,
    .invoke "submit" submit,
    .decision "inspect" submit ]

#eval do
  IO.println (Json.mkObj [("store", ← vector store), ("protocols", ← vector { protocols with service? := some offered }),
    ("queryOnly", ← vector queryOnly)]).compress
