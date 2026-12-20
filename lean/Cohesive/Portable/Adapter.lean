import Cohesive.Portable.Flow
import Cohesive.Portable.RuntimeWire

/-! Exact adapter selection shared by placement interpreters. The family
chooses its evidence type. Each provider owns a versioned settings codec.
Only data crosses the deployment boundary. -/
namespace Cohesive
open Portable

namespace Portable.Wire.Runtime

/-- A provider profile is the deployment's claim. The host compares the
entire profile with trusted local evidence before decoding any settings. -/
structure AdapterProfile (Evidence : Type) where
  /-- Versioned semantic port implemented by the adapter. -/
  family : IR.Ref
  /-- Exact implementation contract, independent of a resource instance. -/
  provider : IR.Ref
  /-- Exact schema of the provider's configuration object. -/
  schema : IR.Ref
  /-- Family-specific guarantees and constraints. -/
  capabilities : Evidence
  deriving BEq, Lean.ToJson

/-- One resolved adapter instance. Settings exclude credentials and runtime state. -/
structure AdapterSelection (Evidence : Type) where
  /-- Exact profile selected by the author. -/
  profile : AdapterProfile Evidence
  /-- Encoded by the declared provider and strictly decoded by its host registration. -/
  settings : Payload
  deriving Lean.ToJson

end Portable.Wire.Runtime

export Portable.Wire.Runtime (AdapterProfile AdapterSelection)

/-- An authoring extension binds a settings type to its profile. A family
can add typed validation before emitting the selection. -/
structure Adapter (Settings Evidence : Type) where
  /-- The profile shared by every instance of this version. -/
  profile : AdapterProfile Evidence

/-- Lower typed settings for the requested family. Neither configuration
callbacks nor host services are represented in the result. -/
def Adapter.select [Lean.ToJson Settings] (adapter : Adapter Settings Evidence)
    (family : IR.Ref) (settings : Settings) : Except String (AdapterSelection Evidence) := do
  let p := adapter.profile
  unless p.family == family && [p.family, p.provider, p.schema].all Flow.validRef do
    throw s!"invalid adapter contract {p.provider.id} for {family.id}"
  let value := Lean.toJson settings
  let .obj _ := value | throw s!"expected configuration object for {p.provider.id}"
  return ⟨p, value⟩

end Cohesive
