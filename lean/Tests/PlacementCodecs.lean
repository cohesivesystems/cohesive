import Cohesive.Portable.PlacementWire

/-! Lean emits deployment and manifest vectors for Rust. With file arguments
it checks actual Rust explanations including normalized storage evidence. -/
open Lean (Json toJson fromJson?)
open Cohesive.Portable.Wire.Placement

private def vectors : Json := Id.run do
  let limits : Limits := ⟨20, 4096, 4, 6, 5, 100⟩
  let reader : Binding := {
    id := "store/item", schema := "shape", domain := "warehouse", relation := "items"
    adapter := .partitionBatchV2 ⟨4, 128⟩
    indexes := [["tenant", "sku"]], guarantees := [.partitionScope, .complete, .orderedBag]
    transfer? := some ["sku"] }
  let deployment : Deployment := ⟨.boundedMixed limits, .independent, [reader]⟩
  let stages : List Stage := [
    ⟨"root.left", "orders", .statement ⟨"SELECT $1, $2", [.partition, .argument "id"], none⟩⟩,
    ⟨"root.left", "memory", .transfer ["sku"]⟩,
    ⟨"root", "memory", .distinctKeys "sku"⟩,
    ⟨"root.right", "warehouse", .partitionBatch "sku" 4 128 ["sku"]⟩,
    ⟨"root", "memory", .orderedLeftJoin limits 1000⟩]
  let manifest : Manifest := {
    planner := version, query := ⟨"store/availability", 1⟩, source := "Test.lean:1", logical := "logical"
    policy := deployment.policy, consistency := deployment.consistency
    methods := .ofList [(reader.id, [Method.partitionBatch])], bindings := .ofList [(reader.id, reader)]
    requirements := [⟨"root.right", .scan reader.id 2 reader.schema "tenant", .constrained, some 3⟩,
      ⟨"root", .orderedLeftJoin [.scalarEquality], .composed, some 4⟩]
    location := .mixed, decision := .composed, stages
    rejected := [⟨.database, "crossSourceJoin", "root", "separate domains"⟩], physical := "synthetic" }
  return Json.mkObj [("deployment", toJson deployment), ("manifest", toJson manifest)]

private def checkReport (value : Json) : Except String Unit := do
  let report : Manifest ← fromJson? value
  unless report.planner == version do throw "unexpected planner version"
  unless toJson report == value do throw "physical manifest changed on round trip"
  for r in report.requirements do
    match r.stage? with
    | some i =>
      let some stage := report.stages[i]? | throw s!"missing stage {i}"
      unless r.node == stage.node || r.node.startsWith (stage.node ++ ".") do
        throw s!"stage {i} does not cover {r.node}"
    | none => unless r.decision matches .unavailable do
        throw s!"no stage for {r.node}"

def main (paths : List String) : IO Unit := do
  if paths.isEmpty then IO.println vectors.compress
  for path in paths do
    let values : List Json ← IO.ofExcept <| (Json.parse (← IO.FS.readFile path)) >>= fromJson?
    for value in values do IO.ofExcept (checkReport value)
