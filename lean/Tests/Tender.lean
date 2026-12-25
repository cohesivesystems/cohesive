import Examples.Proofs.Tender

/-! Emit the normalized choreography and its independent realization evidence. -/
#eval show IO Unit from do
  let plan ← IO.ofExcept (Freight.realize.mapError (Lean.toJson · |>.compress))
  IO.println (Lean.toJson plan).pretty
