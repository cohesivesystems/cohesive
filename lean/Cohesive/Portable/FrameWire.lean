import Cohesive.Portable.Definitions
import Cohesive.Portable.Requirements

/-!
# Artifact publication profiles

The ordinary JSON envelope binds the exact model bytes. Application frames
also carry a canonical manifest. Rust recomputes its claims from the payload
and compares the complete header before handing the model to the linker.
-/
namespace Cohesive.Portable.Wire

/-- Digest wrapper for applications, standalone queries, schedules and
journal records. The reader borrows the original JSON for `model`. -/
structure ArtifactEnvelope (M : Type) where
  /-- Lowercase SHA-256 of exactly the embedded model bytes. -/
  sha256 : String
  /-- One JSON value without surrounding whitespace. -/
  model : M
  deriving Lean.ToJson, Lean.FromJson

/-- Header members in the exact order required by the frame writer.
Lean JSON objects sort keys, so `toJson` is for structural inspection.
Only the ordered wire encoding may be used to compute a deployment pin. -/
structure Manifest where
  /-- Interpreter profile selected at publication. -/
  language : String
  /-- Exact identity of the embedded application. -/
  root : IR.Ref
  /-- Minimal capability set in ascending token order. -/
  «requires» : List IR.Capability
  /-- Domain-separated digest of the normalized payload. -/
  semanticSha256 : String
  /-- SHA-256 of the original UTF-8 payload. -/
  payloadSha256 : String
  /-- Indexed frames carry every definition pin. Original frames omit this member. -/
  definitions? : Option (List IR.DefinitionPin)
  deriving Lean.ToJson, Lean.FromJson

namespace Frame

/-- Prefix identifying a framed artifact even if the version is unsupported. -/
def magic := "COHESIVE"

/-- Envelope version and encoding, independent of the language profile. -/
def format := magic ++ "/1 json"

/-- Suffix required exactly when the manifest contains a definition index. -/
def indexSuffix := " definitions/1"

/-- Profile requested by the compiler driver and recorded in the manifest. -/
def language := "application/1"

/-- Maximum complete frame size in bytes, including the header and both LFs. -/
def byteLimit : Nat := 8 * 1024 * 1024

/-- Reconstruct the first line, excluding LF. Count bytes even for non-ASCII text. -/
def firstLine (manifest : Manifest) (payload : String) : String :=
  format ++ " " ++ toString payload.utf8ByteSize ++
    if manifest.definitions?.isSome then indexSuffix else ""

end Frame
end Cohesive.Portable.Wire
