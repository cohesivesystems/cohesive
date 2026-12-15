import Cohesive.Portable.FrameWire

/-! Read actual publisher output with the Lean declarations. These are
structural checks on admitted fixtures. Rust verifies digests and canonical
header bytes, and Frame.py independently checks the preimages. -/
open Lean Cohesive.Portable.Wire

private def check (text : String) : Except String Unit := do
  if !text.startsWith Frame.magic then
    let value ← Json.parse text
    let envelope : ArtifactEnvelope Json ← fromJson? value
    unless toJson envelope == value do throw "artifact envelope changed"
    return
  unless text.utf8ByteSize ≤ Frame.byteLimit do throw "oversized frame"
  let first :: header :: rest := text.splitOn "\n" | throw "incomplete header"
  let raw := String.intercalate "\n" rest
  let value ← Json.parse header
  let manifest : Manifest ← fromJson? value
  unless toJson manifest == value do throw "manifest changed"
  unless manifest.language == Frame.language && first == Frame.firstLine manifest raw do
    throw "frame profile or byte count changed"
  let payload ← Json.parse raw
  let app ← (← payload.getObjVal? "model").getObjVal? "application"
  unless toJson manifest.root == app do throw "root mismatch"
  unless toJson manifest.requires == (← payload.getObjVal? "requires") do
    throw "requirements mismatch"

def main (paths : List String) : IO Unit := do
  for path in paths do
    IO.ofExcept (check (← IO.FS.readFile path))
